import Foundation
#if canImport(COnnxRuntime)
import COnnxRuntime // the macOS test build; the app uses its bridging header
#endif

/// openWakeWord's streaming pipeline (https://github.com/dscripka/openWakeWord, utils.AudioFeatures + Model.predict),
/// as Litos.VoiceDrive.Core/WakeWord/WakeWordDetector.cs ports it. Feed 16 kHz mono 16-bit audio in 80 ms chunks
/// (1280 samples); each chunk returns the wake word's score (0–1). Three ONNX models: melspectrogram → speech
/// embedding (Google's speech_embedding) → the wake word classifier. Not thread-safe: one caller at a time.
final class WakeWordDetector {
    static let sampleRate = 16000
    static let chunkSamples = 1280                  // 80 ms
    private static let melContextSamples = 160 * 3 // extra history openWakeWord feeds the mel model
    private static let melBins = 32
    private static let embeddingWindow = 76         // mel frames per embedding
    private static let melFramesPerChunk = 8
    private static let melBufferMax = 10 * 97
    private static let featureBufferMax = 120
    private static let warmUpPredictions = 5        // openWakeWord zeroes the first 5 predictions

    private let mel: OrtModel
    private let embedding: OrtModel
    private let wake: OrtModel
    private let wakeFrames: Int                      // embeddings the classifier looks at (16 for the stock models)
    private var raw: [Int16] = []
    private var melBuffer: [[Float]] = []
    private var features: [[Float]] = []
    private var predictions = 0

    init(melspectrogramModel: Data, embeddingModel: Data, wakeWordModel: Data, seed: UInt64? = nil) throws {
        mel = try OrtModel(melspectrogramModel)
        embedding = try OrtModel(embeddingModel)
        wake = try OrtModel(wakeWordModel)
        guard wake.inputShape.count == 3, wake.inputShape[1] > 0 else {
            throw OrtError(message: "The wake word model's input isn't [1, frames, 96].")
        }
        wakeFrames = Int(wake.inputShape[1])
        try reset(seed: seed)
    }

    /// Loads the three models shipped in the app bundle.
    static func fromBundle(_ bundle: Bundle = .main, wakeModel: String) throws -> WakeWordDetector {
        func data(_ name: String) throws -> Data {
            guard let url = bundle.url(forResource: (name as NSString).deletingPathExtension, withExtension: "onnx") else {
                throw OrtError(message: "\(name) is missing from the app.")
            }
            return try Data(contentsOf: url)
        }
        return try WakeWordDetector(melspectrogramModel: data("melspectrogram.onnx"), embeddingModel: data("embedding_model.onnx"),
                                    wakeWordModel: data(wakeModel))
    }

    /// Clear history, as at start-up: mel buffer of ones, feature buffer from 4 s of quiet random noise.
    func reset(seed: UInt64? = nil) throws {
        raw = []
        predictions = 0
        melBuffer = Array(repeating: Array(repeating: 1, count: Self.melBins), count: Self.embeddingWindow)

        var random = SeededRandom(seed: seed ?? UInt64.random(in: 1...UInt64.max))
        let noise = (0..<(Self.sampleRate * 4)).map { _ in Int16(Int(random.next() % 2000) - 1000) }
        let noiseMel = try melspectrogram(noise)
        features = []
        var start = 0
        while start + Self.embeddingWindow <= noiseMel.count {
            features.append(try embed(noiseMel, start: start))
            start += Self.melFramesPerChunk
        }
    }

    /// Process one 80 ms chunk; returns the wake word score for it.
    func process(_ chunk: [Int16]) throws -> Float {
        guard chunk.count == Self.chunkSamples else { throw OrtError(message: "Chunks must be \(Self.chunkSamples) samples.") }

        // Keep the last chunk plus 3 hops of history for the mel model (fewer at the very start, like the original).
        raw = Array(raw.suffix(Self.melContextSamples)) + chunk

        melBuffer.append(contentsOf: try melspectrogram(raw))
        if melBuffer.count > Self.melBufferMax { melBuffer.removeFirst(melBuffer.count - Self.melBufferMax) }

        features.append(try embed(melBuffer, start: melBuffer.count - Self.embeddingWindow))
        if features.count > Self.featureBufferMax { features.removeFirst(features.count - Self.featureBufferMax) }

        var input: [Float] = []
        input.reserveCapacity(wakeFrames * 96)
        for feature in features.suffix(wakeFrames) { input.append(contentsOf: feature.prefix(96)) }
        let score = try wake.run(input, shape: [1, Int64(wakeFrames), 96]).first ?? 0
        defer { predictions += 1 }
        return predictions < Self.warmUpPredictions ? 0 : score
    }

    private func melspectrogram(_ samples: [Int16]) throws -> [[Float]] {
        let values = try mel.run(samples.map(Float.init), shape: [1, Int64(samples.count)]) // [time, 1, frames, 32]
        let frames = values.count / Self.melBins
        return (0..<frames).map { f in
            (0..<Self.melBins).map { b in values[f * Self.melBins + b] / 10 + 2 }
        }
    }

    private func embed(_ mel: [[Float]], start: Int) throws -> [Float] {
        var input: [Float] = []
        input.reserveCapacity(Self.embeddingWindow * Self.melBins)
        for f in 0..<Self.embeddingWindow { input.append(contentsOf: mel[start + f]) }
        return try embedding.run(input, shape: [1, Int64(Self.embeddingWindow), Int64(Self.melBins), 1])
    }
}

/// SplitMix64: a small seeded generator, so tests are repeatable.
struct SeededRandom {
    private var state: UInt64
    init(seed: UInt64) { state = seed }
    mutating func next() -> UInt64 {
        state &+= 0x9E37_79B9_7F4A_7C15
        var z = state
        z = (z ^ (z >> 30)) &* 0xBF58_476D_1CE4_E5B9
        z = (z ^ (z >> 27)) &* 0x94D0_49BB_1331_11EB
        return z ^ (z >> 31)
    }
}

// ---------- ONNX Runtime, through its C API ----------

struct OrtError: LocalizedError {
    var message: String
    var errorDescription: String? { message }
}

/// The C API's function table, the shared environment and CPU memory info.
private enum Ort {
    static let api: OrtApi = OrtGetApiBase().pointee.GetApi(UInt32(ORT_API_VERSION))!.pointee

    static let env: OpaquePointer = {
        var env: OpaquePointer?
        try! check(api.CreateEnv(ORT_LOGGING_LEVEL_WARNING, "litos-voice-drive", &env))
        return env!
    }()

    static let cpuMemory: OpaquePointer = {
        var info: OpaquePointer?
        try! check(api.CreateCpuMemoryInfo(OrtArenaAllocator, OrtMemTypeDefault, &info))
        return info!
    }()

    static func check(_ status: OpaquePointer?) throws {
        guard let status else { return }
        let message = api.GetErrorMessage(status).map { String(cString: $0) } ?? "unknown error"
        api.ReleaseStatus(status)
        throw OrtError(message: "ONNX Runtime: \(message)")
    }
}

/// One loaded model with a single float input and a single float output.
private final class OrtModel {
    private let session: OpaquePointer
    let inputName: String
    let outputName: String
    let inputShape: [Int64]

    init(_ model: Data) throws {
        let api = Ort.api
        var options: OpaquePointer?
        try Ort.check(api.CreateSessionOptions(&options))
        defer { api.ReleaseSessionOptions(options) }
        try Ort.check(api.SetIntraOpNumThreads(options, 1))
        try Ort.check(api.SetInterOpNumThreads(options, 1))

        var created: OpaquePointer?
        try model.withUnsafeBytes { bytes in
            try Ort.check(api.CreateSessionFromArray(Ort.env, bytes.baseAddress, bytes.count, options, &created))
        }
        guard let created else { throw OrtError(message: "ONNX Runtime returned no session.") }
        session = created

        var allocator: UnsafeMutablePointer<OrtAllocator>?
        try Ort.check(api.GetAllocatorWithDefaultOptions(&allocator))
        func name(_ get: (UnsafeMutablePointer<UnsafeMutablePointer<CChar>?>) -> OpaquePointer?) throws -> String {
            var pointer: UnsafeMutablePointer<CChar>?
            try Ort.check(get(&pointer))
            defer { _ = api.AllocatorFree(allocator, pointer) }
            return String(cString: pointer!)
        }
        inputName = try name { api.SessionGetInputName(created, 0, allocator, $0) }
        outputName = try name { api.SessionGetOutputName(created, 0, allocator, $0) }

        var typeInfo: OpaquePointer?
        try Ort.check(api.SessionGetInputTypeInfo(created, 0, &typeInfo))
        defer { api.ReleaseTypeInfo(typeInfo) }
        var tensorInfo: OpaquePointer?
        try Ort.check(api.CastTypeInfoToTensorInfo(typeInfo, &tensorInfo))
        var count = 0
        try Ort.check(api.GetDimensionsCount(tensorInfo, &count))
        var dims = [Int64](repeating: 0, count: count)
        try Ort.check(api.GetDimensions(tensorInfo, &dims, count))
        inputShape = dims
    }

    deinit { Ort.api.ReleaseSession(session) }

    func run(_ input: [Float], shape: [Int64]) throws -> [Float] {
        let api = Ort.api
        var data = input
        return try data.withUnsafeMutableBytes { bytes -> [Float] in
            var value: OpaquePointer?
            try Ort.check(api.CreateTensorWithDataAsOrtValue(Ort.cpuMemory, bytes.baseAddress, bytes.count, shape, shape.count,
                                                             ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT, &value))
            defer { api.ReleaseValue(value) }

            var output: OpaquePointer?
            try inputName.withCString { inName in
                try outputName.withCString { outName in
                    let inNames: [UnsafePointer<CChar>?] = [inName]
                    let outNames: [UnsafePointer<CChar>?] = [outName]
                    let inputs: [OpaquePointer?] = [value]
                    try Ort.check(api.Run(session, nil, inNames, inputs, 1, outNames, 1, &output))
                }
            }
            defer { api.ReleaseValue(output) }

            var shapeInfo: OpaquePointer?
            try Ort.check(api.GetTensorTypeAndShape(output, &shapeInfo))
            defer { api.ReleaseTensorTypeAndShapeInfo(shapeInfo) }
            var elements = 0
            try Ort.check(api.GetTensorShapeElementCount(shapeInfo, &elements))
            var raw: UnsafeMutableRawPointer?
            try Ort.check(api.GetTensorMutableData(output, &raw))
            let floats = raw!.bindMemory(to: Float.self, capacity: elements)
            return Array(UnsafeBufferPointer(start: floats, count: elements))
        }
    }
}
