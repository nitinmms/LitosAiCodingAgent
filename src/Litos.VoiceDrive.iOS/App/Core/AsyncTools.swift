import Foundation

struct TimeoutError: LocalizedError {
    var errorDescription: String? { "Timed out." }
}

/// Runs `operation`, giving up after `timeout`: nil then. The operation's errors come through; so does the caller
/// being cancelled (as CancellationError). The operation is cancelled and waited for before this returns.
func withTimeout<T>(_ timeout: Duration, _ operation: @escaping @Sendable () async throws -> T) async throws -> T? {
    try await withThrowingTaskGroup(of: Box<T>?.self) { group in
        group.addTask { Box(value: try await operation()) }
        group.addTask {
            try await Task.sleep(for: max(timeout, .zero))
            return nil
        }
        defer { group.cancelAll() }
        return try await group.next()!?.value
    }
}

private struct Box<T>: @unchecked Sendable { var value: T }

/// A one-shot signal (C#'s TaskCompletionSource without a value). Waiting honours task cancellation.
final class Signal: @unchecked Sendable {
    private let lock = NSLock()
    private var fired = false
    private var waiters: [UUID: CheckedContinuation<Void, Error>] = [:]

    var isFired: Bool { lock.withLock { fired } }

    /// Fires once; later calls do nothing.
    func fire() {
        let toResume: [CheckedContinuation<Void, Error>] = lock.withLock {
            if fired { return [] }
            fired = true
            defer { waiters.removeAll() }
            return Array(waiters.values)
        }
        toResume.forEach { $0.resume() }
    }

    func wait() async throws {
        let id = UUID()
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
                lock.lock()
                if fired {
                    lock.unlock()
                    continuation.resume()
                } else if Task.isCancelled {
                    lock.unlock()
                    continuation.resume(throwing: CancellationError())
                } else {
                    waiters[id] = continuation
                    lock.unlock()
                }
            }
        } onCancel: {
            let waiter = lock.withLock { waiters.removeValue(forKey: id) }
            waiter?.resume(throwing: CancellationError())
        }
    }
}

/// An unbounded queue with a timed, cancellable read (C#'s Channel<T> as DriveSession uses it).
final class Inbox<T>: @unchecked Sendable {
    private let lock = NSLock()
    private var buffer: [T] = []
    private var waiters: [(id: UUID, continuation: CheckedContinuation<T?, Error>)] = []
    private var expired: Set<UUID> = []

    func post(_ item: T) {
        lock.lock()
        if waiters.isEmpty {
            buffer.append(item)
            lock.unlock()
        } else {
            let waiter = waiters.removeFirst()
            lock.unlock()
            waiter.continuation.resume(returning: item)
        }
    }

    func tryTake() -> T? {
        lock.withLock { buffer.isEmpty ? nil : buffer.removeFirst() }
    }

    /// The next item; nil if none arrived within `timeout` (nil timeout: wait as long as it takes).
    func next(timeout: Duration? = nil) async throws -> T? {
        if let ready = tryTake() { return ready }
        if let timeout, timeout <= .zero { return nil }
        try Task.checkCancellation()
        let id = UUID()
        let timer = timeout.map { timeout in
            Task { [weak self] in
                try? await Task.sleep(for: timeout)
                if !Task.isCancelled { self?.resolve(id, .success(nil)) }
            }
        }
        defer {
            timer?.cancel()
            lock.withLock { _ = expired.remove(id) }
        }
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<T?, Error>) in
                lock.lock()
                if !buffer.isEmpty {
                    let item = buffer.removeFirst()
                    lock.unlock()
                    continuation.resume(returning: item)
                } else if expired.remove(id) != nil {
                    lock.unlock()
                    continuation.resume(returning: nil)
                } else if Task.isCancelled {
                    lock.unlock()
                    continuation.resume(throwing: CancellationError())
                } else {
                    waiters.append((id, continuation))
                    lock.unlock()
                }
            }
        } onCancel: {
            resolve(id, .failure(CancellationError()))
        }
    }

    private func resolve(_ id: UUID, _ result: Result<T?, Error>) {
        lock.lock()
        guard let index = waiters.firstIndex(where: { $0.id == id }) else {
            // Not registered yet: the registration will see this and finish at once.
            if case .success = result { expired.insert(id) }
            lock.unlock()
            return
        }
        let waiter = waiters.remove(at: index)
        lock.unlock()
        waiter.continuation.resume(with: result)
    }
}

extension Duration {
    var seconds: Double {
        let parts = components
        return Double(parts.seconds) + Double(parts.attoseconds) / 1e18
    }
}
