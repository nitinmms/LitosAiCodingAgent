import CryptoKit
import Foundation

/// The phone's side of the two FIFO queues: send requests, take replies.
protocol PhoneQueue: AnyObject, Sendable {
    func send(_ request: VoiceRequest) async throws

    /// Long-polls the replies queue (up to 20 s) and returns what arrived, deleting every message it read,
    /// junk included: a reply is acted on at most once, and an unreadable one would otherwise come back forever.
    func receive() async throws -> [VoiceReply]
}

/// AWS Signature Version 4, enough for SQS's JSON protocol (one POST to "/" with a JSON body).
/// https://docs.aws.amazon.com/IAM/latest/UserGuide/reference_sigv-create-signed-request.html
struct AwsSigner {
    var accessKeyId: String
    var secretAccessKey: String
    var region: String
    var service: String

    /// The headers to add, Authorization included. `headers` must hold every header that is to be signed (host too).
    func sign(method: String, path: String, query: String = "", headers: [String: String], body: Data, date: Date) -> [String: String] {
        let amzDate = Self.stamp(date, "yyyyMMdd'T'HHmmss'Z'")
        let day = Self.stamp(date, "yyyyMMdd")
        var all = headers
        all["x-amz-date"] = amzDate
        let sorted = all.map { (key: $0.key.lowercased(), value: $0.value.trimmingCharacters(in: .whitespaces)) }
            .sorted { $0.key < $1.key }
        let canonicalHeaders = sorted.map { "\($0.key):\($0.value)\n" }.joined()
        let signedHeaders = sorted.map(\.key).joined(separator: ";")
        let canonicalRequest = [method, path, query, canonicalHeaders, signedHeaders, Self.hex(SHA256.hash(data: body))]
            .joined(separator: "\n")
        let scope = "\(day)/\(region)/\(service)/aws4_request"
        let stringToSign = ["AWS4-HMAC-SHA256", amzDate, scope, Self.hex(SHA256.hash(data: Data(canonicalRequest.utf8)))]
            .joined(separator: "\n")

        var key = SymmetricKey(data: Data("AWS4\(secretAccessKey)".utf8))
        for part in [day, region, service, "aws4_request"] {
            key = SymmetricKey(data: Data(HMAC<SHA256>.authenticationCode(for: Data(part.utf8), using: key)))
        }
        let signature = Self.hex(HMAC<SHA256>.authenticationCode(for: Data(stringToSign.utf8), using: key))
        all["Authorization"] = "AWS4-HMAC-SHA256 Credential=\(accessKeyId)/\(scope), SignedHeaders=\(signedHeaders), Signature=\(signature)"
        return all
    }

    private static func stamp(_ date: Date, _ format: String) -> String {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.timeZone = TimeZone(identifier: "UTC")
        formatter.dateFormat = format
        return formatter.string(from: date)
    }

    private static func hex<D: Sequence>(_ digest: D) -> String where D.Element == UInt8 {
        digest.map { String(format: "%02x", $0) }.joined()
    }
}

struct AwsError: LocalizedError {
    var status: Int
    var code: String
    var message: String
    var errorDescription: String? { message.isEmpty ? "\(code) (HTTP \(status))" : "\(code): \(message)" }
}

/// SQS over its JSON protocol (AmazonSQS.SendMessage etc.), signed with the phone's own key from the pairing.
final class SqsPhoneQueue: PhoneQueue, @unchecked Sendable {
    private let pairing: PhonePairing
    private let signer: AwsSigner
    private let endpoint: URL
    private let session: URLSession

    init(pairing: PhonePairing) {
        self.pairing = pairing
        signer = AwsSigner(accessKeyId: pairing.accessKeyId, secretAccessKey: pairing.secretAccessKey, region: pairing.region, service: "sqs")
        endpoint = URL(string: "https://sqs.\(pairing.region).amazonaws.com/")!
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 30 // the long poll holds a request for 20 s
        config.waitsForConnectivity = false
        session = URLSession(configuration: config)
    }

    deinit { session.invalidateAndCancel() }

    func send(_ request: VoiceRequest) async throws {
        _ = try await call("SendMessage", [
            "QueueUrl": pairing.requestQueueUrl,
            "MessageBody": VoiceProtocol.encode(request),
            "MessageGroupId": request.sessionId,
            "MessageDeduplicationId": request.deduplicationId,
        ])
    }

    func receive() async throws -> [VoiceReply] {
        let response = try await call("ReceiveMessage", [
            "QueueUrl": pairing.replyQueueUrl,
            "WaitTimeSeconds": 20,
            "MaxNumberOfMessages": 10,
        ])
        var replies: [VoiceReply] = []
        for message in response["Messages"] as? [[String: Any]] ?? [] {
            if let handle = message["ReceiptHandle"] as? String {
                _ = try await call("DeleteMessage", ["QueueUrl": pairing.replyQueueUrl, "ReceiptHandle": handle])
            }
            if let body = message["Body"] as? String,
               let reply = VoiceProtocol.decode(VoiceReply.self, from: body), reply.v == VoiceProtocol.version {
                replies.append(reply)
            }
        }
        return replies
    }

    private func call(_ action: String, _ parameters: [String: Any]) async throws -> [String: Any] {
        let body = try JSONSerialization.data(withJSONObject: parameters)
        let headers = signer.sign(method: "POST", path: "/", headers: [
            "host": endpoint.host!,
            "content-type": "application/x-amz-json-1.0",
            "x-amz-target": "AmazonSQS.\(action)",
        ], body: body, date: Date())
        var request = URLRequest(url: endpoint)
        request.httpMethod = "POST"
        request.httpBody = body
        for (name, value) in headers where name != "host" { request.setValue(value, forHTTPHeaderField: name) }

        let (data, response) = try await session.data(for: request)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        let json = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] ?? [:]
        guard (200..<300).contains(status) else {
            let type = (json["__type"] as? String)?.split(separator: "#").last.map(String.init) ?? "HTTP \(status)"
            let message = json["message"] as? String ?? json["Message"] as? String ?? ""
            throw AwsError(status: status, code: type, message: message)
        }
        return json
    }
}

/// The Settings screen's "Test" button when no drive is running: one ping, waiting for its ack.
/// (During a drive DriveSession.ping() is used instead, as the drive owns the replies queue.)
enum LinkCheck {
    /// Round-trip time, or nil if the PC didn't answer in time. Send failures throw.
    static func ping(queue: PhoneQueue, deviceId: String, timeout: Duration) async throws -> Duration? {
        let turnId = newId()
        let clock = ContinuousClock()
        let start = clock.now
        try await queue.send(.ping(deviceId: deviceId, sessionId: "check-" + turnId.prefix(8), turnId: turnId))
        let deadline = start.advanced(by: timeout)
        while clock.now < deadline {
            // Anything else on the queue is a leftover from an earlier drive; reading it also clears it.
            let left = deadline - clock.now
            guard let replies = try await withTimeout(left, { try await queue.receive() }) else { return nil }
            if replies.contains(where: { $0.turnId == turnId && $0.type == VoiceReplyTypes.ack }) {
                return clock.now - start
            }
        }
        return nil
    }
}

func newId() -> String { UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased() }
