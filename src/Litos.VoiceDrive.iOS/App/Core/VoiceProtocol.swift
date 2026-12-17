import Foundation

// The messages on the two SQS FIFO queues, as Litos.VoiceDrive.Contracts/VoiceMessages.cs defines them
// (docs/ReadMe_VoiceDrive.md §5). The PC side is .NET with JsonSerializerDefaults.Web: camelCase names,
// nulls left out, dates as ISO 8601 with an offset.

/// Phone → PC, on the requests queue. `text` is only set for a turn.
struct VoiceRequest: Codable, Equatable {
    var v: Int
    var type: String
    var deviceId: String
    var sessionId: String
    var turnId: String
    var text: String?
    var sentAt: Date

    static func turn(deviceId: String, sessionId: String, turnId: String, text: String, sentAt: Date = Date()) -> VoiceRequest {
        VoiceRequest(v: VoiceProtocol.version, type: VoiceRequestTypes.turn, deviceId: deviceId, sessionId: sessionId, turnId: turnId, text: text, sentAt: sentAt)
    }

    static func cancel(deviceId: String, sessionId: String, turnId: String, sentAt: Date = Date()) -> VoiceRequest {
        VoiceRequest(v: VoiceProtocol.version, type: VoiceRequestTypes.cancel, deviceId: deviceId, sessionId: sessionId, turnId: turnId, text: nil, sentAt: sentAt)
    }

    static func ping(deviceId: String, sessionId: String, turnId: String, sentAt: Date = Date()) -> VoiceRequest {
        VoiceRequest(v: VoiceProtocol.version, type: VoiceRequestTypes.ping, deviceId: deviceId, sessionId: sessionId, turnId: turnId, text: nil, sentAt: sentAt)
    }

    /// The FIFO deduplication id: a resend of the same request is dropped by SQS, so a retry never runs a turn twice.
    var deduplicationId: String { type == VoiceRequestTypes.turn ? turnId : "\(turnId):\(type)" }
}

enum VoiceRequestTypes {
    static let turn = "turn"
    static let cancel = "cancel"
    static let ping = "ping"
}

/// PC → phone, on the replies queue. `seq` orders the replies of one turn. `file` is set only on a `file` reply,
/// which belongs to no turn: its turnId is `file-{fileId}` and the phone handles it whenever it arrives.
struct VoiceReply: Codable, Equatable {
    var v: Int
    var type: String
    var turnId: String
    var seq: Int
    var text: String?
    var file: VoiceFile?

    init(v: Int = VoiceProtocol.version, type: String, turnId: String, seq: Int, text: String? = nil, file: VoiceFile? = nil) {
        self.v = v
        self.type = type
        self.turnId = turnId
        self.seq = seq
        self.text = text
        self.file = file
    }

    static func forFile(_ file: VoiceFile) -> VoiceReply {
        VoiceReply(type: VoiceReplyTypes.file, turnId: "file-" + file.fileId, seq: 0, file: file)
    }
}

/// A file Litos sent to the phone: fetched with `url` (a pre-signed S3 GET that works until `expiresAt`).
struct VoiceFile: Codable, Equatable {
    var fileId: String
    var name: String
    var size: Int64
    var contentType: String?
    var url: String
    var expiresAt: Date
}

enum VoiceReplyTypes {
    /// The bridge picked up the request; the PC is alive.
    static let ack = "ack"
    /// A short spoken line about a tool the agent just started.
    static let tool = "tool"
    /// One finished, speakable sentence of the answer.
    static let say = "say"
    /// The turn is over; the phone goes back to listening.
    static let done = "done"
    /// The turn failed or was refused; the text is already fit to speak.
    static let error = "error"
    /// A file to download and keep. Not part of any turn.
    static let file = "file"
    /// A line to speak at the next quiet moment, not part of any turn: a background job finished or failed
    /// (docs/ReadMe_VoiceDriveConversation.md §6). Its turnId is `notice-{id}`.
    static let notice = "notice"
}

/// What the pairing QR code on Litos.Api's Voice page carries to the phone.
struct VoicePairingPayload: Codable {
    var v: Int
    var requestQueueUrl: String?
    var replyQueueUrl: String?
    var deviceId: String?
    var accessKeyId: String?
    var secretAccessKey: String?
}

enum VoiceProtocol {
    static let version = 1

    static func encode<T: Encodable>(_ message: T) -> String {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .custom { date, encoder in
            var container = encoder.singleValueContainer()
            try container.encode(formatDate(date))
        }
        encoder.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
        // Optional nils are left out by the synthesised Codable conformance, matching WhenWritingNull.
        return String(decoding: (try? encoder.encode(message)) ?? Data("{}".utf8), as: UTF8.self)
    }

    /// Nil for anything that isn't a well-formed message of this shape, never a thrown error: a queue can always hold junk.
    /// Property names are matched case-insensitively, as .NET's Web defaults do.
    static func decode<T: Decodable>(_ type: T.Type, from json: String) -> T? {
        guard let data = json.data(using: .utf8),
              let object = try? JSONSerialization.jsonObject(with: data),
              let normalised = try? JSONSerialization.data(withJSONObject: camelCaseKeys(object)) else { return nil }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .custom { decoder in
            let container = try decoder.singleValueContainer()
            let text = try container.decode(String.self)
            guard let date = parseDate(text) else {
                throw DecodingError.dataCorruptedError(in: container, debugDescription: "Not an ISO 8601 date: \(text)")
            }
            return date
        }
        return try? decoder.decode(T.self, from: normalised)
    }

    /// The AWS region a queue lives in, read from its URL (https://sqs.{region}.amazonaws.com/{account}/{name}).
    static func regionFromQueueUrl(_ queueUrl: String?) -> String? {
        guard let queueUrl, let url = URL(string: queueUrl), url.scheme != nil, let host = url.host else { return nil }
        let parts = host.split(separator: ".", omittingEmptySubsequences: false).map(String.init)
        return parts.count >= 4 && parts[0] == "sqs" && parts[parts.count - 2] == "amazonaws" ? parts[1] : nil
    }

    // ---------- dates ----------

    static func formatDate(_ date: Date) -> String {
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return formatter.string(from: date)
    }

    /// ISO 8601 with or without fractional seconds. .NET writes up to 7 fractional digits, which
    /// ISO8601DateFormatter doesn't read, so the fraction is cut to milliseconds first.
    static func parseDate(_ text: String) -> Date? {
        var trimmed = text
        if let dot = text.firstIndex(of: ".") {
            let digits = text[text.index(after: dot)...].prefix(while: \.isNumber)
            let end = text.index(text.index(after: dot), offsetBy: digits.count)
            let millis = String(digits.prefix(3)).padding(toLength: 3, withPad: "0", startingAt: 0)
            trimmed = String(text[..<dot]) + "." + millis + String(text[end...])
        }
        let withFraction = ISO8601DateFormatter()
        withFraction.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let date = withFraction.date(from: trimmed) { return date }
        let plain = ISO8601DateFormatter()
        plain.formatOptions = [.withInternetDateTime]
        return plain.date(from: trimmed)
    }

    /// Lower-cases the first letter of every key, so "TurnId" and "turnId" both decode.
    private static func camelCaseKeys(_ value: Any) -> Any {
        if let dictionary = value as? [String: Any] {
            var result: [String: Any] = [:]
            for (key, inner) in dictionary {
                let camel = key.isEmpty ? key : key.prefix(1).lowercased() + key.dropFirst()
                result[camel] = camelCaseKeys(inner)
            }
            return result
        }
        if let array = value as? [Any] { return array.map(camelCaseKeys) }
        return value
    }
}
