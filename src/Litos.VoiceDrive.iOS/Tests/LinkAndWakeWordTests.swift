import XCTest
@testable import LitosVoiceDrive

/// tests/Litos.VoiceDrive.Core.Tests/PairingAndWakeWordTests.cs, plus the parts the Swift port adds
/// (the JSON the .NET side writes, and AWS signing, which the C# app got from the AWS SDK).
final class PhonePairingTests: XCTestCase {
    static let requests = "https://sqs.us-east-1.amazonaws.com/123456789012/litos-voice-requests.fifo"
    static let replies = "https://sqs.us-east-1.amazonaws.com/123456789012/litos-voice-replies.fifo"
    static let now = Date(timeIntervalSince1970: 1_797_328_800) // 2026-12-15 10:00 UTC

    static func code(v: Int = 1, requests: String = requests, replies: String = replies, device: String = "phone-1",
                     keyId: String? = "AKIAEXAMPLEKEY1234", secret: String? = "secret") -> String {
        VoiceProtocol.encode(VoicePairingPayload(v: v, requestQueueUrl: requests, replyQueueUrl: replies, deviceId: device,
                                                 accessKeyId: keyId, secretAccessKey: secret))
    }

    func problem(_ text: String?) -> String {
        if case let .failure(problem) = PhonePairing.fromQrText(text, now: Self.now) { return problem.text }
        return "(paired)"
    }

    func testValidCode_GivesThePairing() throws {
        let pairing = try PhonePairing.fromQrText(Self.code(), now: Self.now).get()

        XCTAssertEqual(pairing.requestQueueUrl, Self.requests)
        XCTAssertEqual(pairing.replyQueueUrl, Self.replies)
        XCTAssertEqual(pairing.deviceId, "phone-1")
        XCTAssertEqual(pairing.region, "us-east-1")
        XCTAssertEqual(pairing.pairedAt, Self.now)
        XCTAssertEqual(pairing.maskedKeyId, "**************1234")
    }

    /// What Litos.Api's Voice page actually puts in the QR code (.NET, camelCase).
    func testCodeAsTheDotNetSideWritesIt_IsRead() throws {
        let json = #"{"v":1,"requestQueueUrl":"\#(Self.requests)","replyQueueUrl":"\#(Self.replies)","deviceId":"car-phone","accessKeyId":" AKIA1234 ","secretAccessKey":"s3cr3t"}"#
        let pairing = try PhonePairing.fromQrText(json, now: Self.now).get()
        XCTAssertEqual(pairing.deviceId, "car-phone")
        XCTAssertEqual(pairing.accessKeyId, "AKIA1234")
    }

    func testSomeOtherQrCode_IsRefused() {
        for text in [nil, "", "https://example.com/some-other-qr", #"{"hello":1}"#] {
            XCTAssertTrue(problem(text).contains("isn't a Litos pairing code"), text ?? "nil")
        }
    }

    func testOtherProtocolVersion_IsRefused() {
        XCTAssertTrue(problem(Self.code(v: 2)).contains("different version"))
    }

    func testQueuesInDifferentRegions_AreRefused() {
        XCTAssertTrue(problem(Self.code(replies: Self.replies.replacingOccurrences(of: "us-east-1", with: "eu-west-1"))).contains("different AWS regions"))
    }

    func testNonSqsUrl_IsRefused() {
        XCTAssertTrue(problem(Self.code(requests: "https://example.com/queue")).contains("aren't Amazon SQS queue URLs"))
    }

    func testCodeWithoutThePhonesKey_IsRefused() {
        for (keyId, secret) in [(nil, "secret"), ("AKIA1", nil), (" ", "secret")] as [(String?, String?)] {
            XCTAssertTrue(problem(Self.code(keyId: keyId, secret: secret)).contains("no AWS key for the phone"))
        }
    }
}

final class VoiceProtocolTests: XCTestCase {
    /// A reply as Litos.Api writes it: .NET's seven-digit fractions and an offset.
    func testReplyFromTheDotNetSide_IsRead() throws {
        let json = #"{"v":1,"type":"file","turnId":"file-abc","seq":0,"file":{"fileId":"abc","name":"plan.pdf","size":2048,"contentType":"application/pdf","url":"https://s3/x","expiresAt":"2026-12-22T09:15:30.1234567+00:00"}}"#
        let reply = try XCTUnwrap(VoiceProtocol.decode(VoiceReply.self, from: json))
        XCTAssertEqual(reply.type, VoiceReplyTypes.file)
        XCTAssertEqual(reply.file?.name, "plan.pdf")
        XCTAssertEqual(reply.file?.size, 2048)
        XCTAssertEqual(reply.file?.expiresAt.timeIntervalSince1970 ?? 0, 1_797_930_930.123, accuracy: 0.001)
    }

    func testPascalCaseNames_AreReadToo() {
        let reply = VoiceProtocol.decode(VoiceReply.self, from: #"{"V":1,"Type":"say","TurnId":"t1","Seq":2,"Text":"Hello."}"#)
        XCTAssertEqual(reply?.text, "Hello.")
        XCTAssertEqual(reply?.seq, 2)
    }

    func testJunk_IsNil() {
        XCTAssertNil(VoiceProtocol.decode(VoiceReply.self, from: "not json"))
        XCTAssertNil(VoiceProtocol.decode(VoiceReply.self, from: #"{"v":1}"#))
    }

    func testRequest_IsWrittenAsTheDotNetSideReadsIt() throws {
        let request = VoiceRequest.ping(deviceId: "phone-1", sessionId: "s1", turnId: "t1", sentAt: Date(timeIntervalSince1970: 0))
        let json = VoiceProtocol.encode(request)
        XCTAssertEqual(json, #"{"deviceId":"phone-1","sentAt":"1970-01-01T00:00:00.000Z","sessionId":"s1","turnId":"t1","type":"ping","v":1}"#)
        XCTAssertEqual(request.deduplicationId, "t1:ping")
        XCTAssertEqual(VoiceRequest.turn(deviceId: "d", sessionId: "s", turnId: "t9", text: "hi").deduplicationId, "t9")
    }

    func testRegionFromQueueUrl() {
        XCTAssertEqual(VoiceProtocol.regionFromQueueUrl("https://sqs.ap-south-1.amazonaws.com/1/q.fifo"), "ap-south-1")
        XCTAssertNil(VoiceProtocol.regionFromQueueUrl("https://example.com/q"))
        XCTAssertNil(VoiceProtocol.regionFromQueueUrl("not a url"))
    }
}

final class AwsSignerTests: XCTestCase {
    /// AWS's published Signature Version 4 test suite, case "get-vanilla".
    func testGetVanilla_MatchesTheAwsTestSuite() {
        let signer = AwsSigner(accessKeyId: "AKIDEXAMPLE", secretAccessKey: "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY",
                               region: "us-east-1", service: "service")
        let date = Date(timeIntervalSince1970: 1_440_938_160) // 2015-08-30T12:36:00Z
        let headers = signer.sign(method: "GET", path: "/", headers: ["host": "example.amazonaws.com"], body: Data(), date: date)
        XCTAssertEqual(headers["x-amz-date"], "20150830T123600Z")
        XCTAssertEqual(headers["Authorization"],
                       "AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/20150830/us-east-1/service/aws4_request, SignedHeaders=host;x-amz-date, Signature=5fa00fa31553b73ebf1942676e86291e8372ff2a2260956d9b8aae1d763fbf31")
    }
}

final class LinkCheckTests: XCTestCase {
    func testAck_GivesTheRoundTrip_AndLeftoversAreSkipped() async throws {
        let queue = FakePhoneQueue()
        queue.respond = { request, q in
            q.reply("leftover-from-a-drive", VoiceReplyTypes.say, 3, "old")
            q.reply(request.turnId, VoiceReplyTypes.ack, 0)
        }

        let latency = try await LinkCheck.ping(queue: queue, deviceId: "phone-1", timeout: .seconds(2))

        XCTAssertNotNil(latency)
        XCTAssertEqual(queue.sent.count, 1)
        XCTAssertEqual(queue.sent.first?.type, VoiceRequestTypes.ping)
        XCTAssertTrue(queue.sent.first?.sessionId.hasPrefix("check-") ?? false)
    }

    func testNoAck_GivesNil() async throws {
        let queue = FakePhoneQueue()
        queue.respond = { _, _ in }

        let latency = try await LinkCheck.ping(queue: queue, deviceId: "phone-1", timeout: .milliseconds(150))
        XCTAssertNil(latency)
    }
}

final class WakeWordDetectorTests: XCTestCase {
    /// In the app's bundle on iOS; straight from the repository when the tests run on the Mac (swift test).
    static func resource(_ name: String, _ ext: String, repoFolder: String) throws -> URL {
        for bundle in [Bundle(for: DriveSession.self), Bundle(for: WakeWordDetectorTests.self)] {
            if let url = bundle.url(forResource: name, withExtension: ext) { return url }
        }
        let repo = URL(fileURLWithPath: #filePath).deletingLastPathComponent().appendingPathComponent("../../..").standardized
        let url = repo.appendingPathComponent(repoFolder).appendingPathComponent("\(name).\(ext)")
        guard FileManager.default.fileExists(atPath: url.path) else { throw OrtError(message: "\(name).\(ext) missing") }
        return url
    }

    func detector() throws -> WakeWordDetector {
        func model(_ name: String) throws -> Data {
            try Data(contentsOf: Self.resource(name, "onnx", repoFolder: "src/Litos.VoiceDrive.Core/Models"))
        }
        return try WakeWordDetector(melspectrogramModel: model("melspectrogram"), embeddingModel: model("embedding_model"),
                                    wakeWordModel: model("hey_jarvis_v0.1"), seed: 1)
    }

    /// 2 s of silence, the clip, 1 s of silence, scored chunk by chunk.
    func scores(_ detector: WakeWordDetector, _ clip: String) throws -> [Float] {
        let url = try Self.resource(clip, "wav", repoFolder: "tests/Litos.VoiceDrive.Core.Tests/Audio")
        let bytes = try Data(contentsOf: url)
        let speech: [Int16] = bytes.dropFirst(44).withUnsafeBytes { Array($0.bindMemory(to: Int16.self)) }
        let audio = [Int16](repeating: 0, count: 32000) + speech + [Int16](repeating: 0, count: 16000)
        var scores: [Float] = []
        var i = 0
        while i + WakeWordDetector.chunkSamples <= audio.count {
            scores.append(try detector.process(Array(audio[i..<(i + WakeWordDetector.chunkSamples)])))
            i += WakeWordDetector.chunkSamples
        }
        return scores
    }

    // Python openwakeword 0.6.0 gives a peak of 0.998 at chunk 38 for this clip and 0.000 for the other (2026-12-15).
    func testHeyJarvis_Fires_LikeThePythonOriginal() throws {
        let scores = try scores(detector(), "hey-jarvis")
        let peak = scores.max()!
        XCTAssertGreaterThan(peak, 0.95, "peak \(peak)")
        XCTAssertEqual(scores.firstIndex(of: peak), 38)
        XCTAssertTrue(scores.prefix(30).allSatisfy { $0 < 0.05 })
    }

    func testOrdinarySentence_DoesNotFire() throws {
        XCTAssertLessThan(try scores(detector(), "turn-left").max()!, 0.05)
    }

    func testReset_ForgetsTheWakeWord() throws {
        let detector = try detector()
        _ = try scores(detector, "hey-jarvis")

        try detector.reset(seed: 1)

        XCTAssertEqual(try detector.process([Int16](repeating: 0, count: WakeWordDetector.chunkSamples)), 0) // warm-up predictions are zero
    }

    func testWrongChunkSize_IsRefused() throws {
        XCTAssertThrowsError(try detector().process([Int16](repeating: 0, count: 100)))
    }
}
