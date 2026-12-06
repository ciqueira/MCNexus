import Foundation

final class AppReleaseProvider: ReleaseProvider, @unchecked Sendable {
    private let backendService: AppBackendService
    private let releasesCache: BackendReleasesCache
    private let machineFingerprintProvider: @Sendable () -> String
    private let machineBindingProvider: @Sendable (String) -> String

    init(
        backendService: AppBackendService = AppBackendService(),
        releasesCache: BackendReleasesCache = BackendReleasesCache(),
        machineFingerprintProvider: @escaping @Sendable () -> String = { MachineFingerprint.hashedFingerprint() },
        machineBindingProvider: @escaping @Sendable (String) -> String = { MachineFingerprint.machineBinding(for: $0) }
    ) {
        self.backendService = backendService
        self.releasesCache = releasesCache
        self.machineFingerprintProvider = machineFingerprintProvider
        self.machineBindingProvider = machineBindingProvider
    }

    convenience init(licenseProvider: AppLicenseBackendProvider) {
        self.init(
            backendService: licenseProvider.sharedBackendService,
            releasesCache: licenseProvider.sharedReleasesCache
        )
    }

    func listReleases(licenseKey: String) async throws -> [ReleaseInfo] {
        await releasesCache.releases(for: licenseKey).filter(\.isCurrentPlatform)
    }

    func downloadRelease(
        releaseId: String,
        productID: String,
        licenseKey: String?,
        channel: String,
        tenantId: String?,
        progress: @escaping @Sendable (DownloadProgress) -> Void
    ) async throws -> URL {
        guard let licenseKey else {
            throw AppBackendError.http(statusCode: 400, payload: AppBackendErrorDTO(
                code: "missing_token",
                message: "License key is required"
            ))
        }

        let sessionToken = await backendService.sessionTokens.token(for: licenseKey)
        let binding = tenantId?
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .nilIfEmpty
            .map { machineBindingProvider($0) }

        let request = ResolveDownloadRequestDTO(
            platform: "macos",
            machineFingerprint: machineFingerprintProvider(),
            machineBinding: binding
        )

        let resolved = try await backendService.resolveDownload(
            releaseId: releaseId,
            request: request,
            sessionToken: sessionToken
        )

        let initialTotal = resolved.fileSize.map { Int64($0) } ?? 0
        progress(.downloading(DownloadStats(fraction: 0.0, bytesWritten: 0, bytesTotal: initialTotal)))
        let localURL = try await backendService.downloadFile(
            from: resolved.url,
            suggestedName: resolved.name,
            knownFileSize: resolved.fileSize.map { Int64($0) },
            // Same `resolved` response as `url`/`fileSize` above — PLAN §4.2.
            expectedSHA256: resolved.sha256,
            channel: channel
        ) { fraction, bytesWritten, bytesTotal in
            progress(.downloading(DownloadStats(fraction: fraction, bytesWritten: bytesWritten, bytesTotal: bytesTotal)))
        }
        progress(.completed(localURL: localURL))
        return localURL
    }
}

private extension String {
    var nilIfEmpty: String? {
        isEmpty ? nil : self
    }
}
