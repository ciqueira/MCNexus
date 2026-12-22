import Foundation
import Network
import Combine

/// Passive network reachability service utilizing NWPathMonitor on Darwin.
/// Emits state transitions without active probing (no ICMP/HTTP probes).
/// Preserves calm sync behavior by respecting cellular/expensive connections (path.isExpensive).
@MainActor
final class NetworkReachabilityService: ObservableObject {
    static let shared = NetworkReachabilityService()

    @Published private(set) var isConnected: Bool = true

    private let monitor = NWPathMonitor()
    private let monitorQueue = DispatchQueue(label: "com.mcappstools.networkmonitor", qos: .utility)
    private var hasReceivedInitialUpdate: Bool = false
    private var initialStatusContinuations: [CheckedContinuation<Bool, Never>] = []

    private init() {
        monitor.pathUpdateHandler = { [weak self] path in
            let satisfied = (path.status == .satisfied)
            Task { @MainActor in
                guard let self else { return }
                self.isConnected = satisfied
                if !self.hasReceivedInitialUpdate {
                    self.hasReceivedInitialUpdate = true
                    let pending = self.initialStatusContinuations
                    self.initialStatusContinuations.removeAll()
                    for continuation in pending {
                        continuation.resume(returning: satisfied)
                    }
                }
            }
        }
        monitor.start(queue: monitorQueue)
    }

    func waitForInitialStatus(timeout: Duration = .milliseconds(250)) async -> Bool {
        if hasReceivedInitialUpdate {
            return isConnected
        }
        return await withCheckedContinuation { continuation in
            initialStatusContinuations.append(continuation)
            Task { @MainActor [weak self] in
                try? await Task.sleep(for: timeout)
                guard let self, !self.hasReceivedInitialUpdate else { return }
                self.hasReceivedInitialUpdate = true
                let pending = self.initialStatusContinuations
                self.initialStatusContinuations.removeAll()
                for pendingContinuation in pending {
                    pendingContinuation.resume(returning: self.isConnected)
                }
            }
        }
    }

    deinit {
        monitor.cancel()
    }
}
