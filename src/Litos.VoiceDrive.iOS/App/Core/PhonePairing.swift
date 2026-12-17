import Foundation

/// What the phone keeps after scanning the pairing QR on Litos.Api's Voice page: the two queues, this phone's
/// device id and its own AWS key (the IAM user litos-voice-phone, which can only send requests and read replies).
/// The app keeps it in the Keychain (PairingStore).
struct PhonePairing: Codable, Equatable {
    var requestQueueUrl: String
    var replyQueueUrl: String
    var deviceId: String
    var accessKeyId: String
    var secretAccessKey: String
    var pairedAt: Date

    var region: String { VoiceProtocol.regionFromQueueUrl(requestQueueUrl) ?? "" }

    /// The key id with all but its last 4 characters hidden, for the settings screen.
    var maskedKeyId: String {
        accessKeyId.count <= 4 ? "****" : String(repeating: "*", count: accessKeyId.count - 4) + accessKeyId.suffix(4)
    }

    enum Problem: Error, Equatable {
        case message(String)
        var text: String { if case let .message(text) = self { return text }; return "" }
    }

    /// Reads a scanned pairing code. Fails with a reason a person can act on when it isn't a usable Litos
    /// pairing code: a camera can read any QR code.
    static func fromQrText(_ text: String?, now: Date = Date()) -> Result<PhonePairing, Problem> {
        let trimmed = text?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        let payload = trimmed.isEmpty ? nil : VoiceProtocol.decode(VoicePairingPayload.self, from: trimmed)
        guard let payload, let requests = payload.requestQueueUrl, let replies = payload.replyQueueUrl else {
            return .failure(.message("That isn't a Litos pairing code. On the PC, open the Litos admin page, then Voice, then Pair a phone."))
        }
        if payload.v != VoiceProtocol.version {
            return .failure(.message("This pairing code is for a different version of Litos Voice Drive (code v\(payload.v), app v\(VoiceProtocol.version)). Update the app or Litos."))
        }
        guard let requestRegion = VoiceProtocol.regionFromQueueUrl(requests),
              let replyRegion = VoiceProtocol.regionFromQueueUrl(replies) else {
            return .failure(.message("The queue addresses in this code aren't Amazon SQS queue URLs. Check the queues on the PC's Voice page."))
        }
        if requestRegion != replyRegion {
            return .failure(.message("The two queues are in different AWS regions (\(requestRegion) and \(replyRegion)). Create them in the same region."))
        }
        guard let deviceId = payload.deviceId, !deviceId.trimmingCharacters(in: .whitespaces).isEmpty else {
            return .failure(.message("This pairing code has no device id. Make a new code on the PC's Voice page."))
        }
        let keyId = payload.accessKeyId?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        let secret = payload.secretAccessKey?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        if keyId.isEmpty || secret.isEmpty {
            return .failure(.message("This code has no AWS key for the phone. On the PC's Voice page, fill in the phone's access key id and secret before showing the code."))
        }
        return .success(PhonePairing(requestQueueUrl: requests, replyQueueUrl: replies, deviceId: deviceId,
                                     accessKeyId: keyId, secretAccessKey: secret, pairedAt: now))
    }
}
