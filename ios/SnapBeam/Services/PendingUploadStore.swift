import Foundation
import UIKit
import ImageIO

struct PendingPhoto: Identifiable, Equatable {
    let id: String
    let fileURL: URL
    let createdAt: Date
    let fileSizeBytes: Int64
}

/// Manages temporary offline photos stored strictly inside SnapBeam's private sandbox.
/// Photos are NEVER written to the iOS Photos Library and are excluded from iCloud Backup.
/// Each file is automatically deleted the instant Windows confirms receipt (HTTP 200).
final class PendingUploadStore {
    static let shared = PendingUploadStore()

    private let maxPendingCount = 100
    private let ioQueue = DispatchQueue(label: "com.nauuuu.snapbeam.pending.io", qos: .userInitiated)
    private let directoryURL: URL

    private init() {
        let appSupport = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? FileManager.default.temporaryDirectory
        directoryURL = appSupport.appendingPathComponent("SnapBeamPending", isDirectory: true)
        ensureDirectory()
    }

    private func ensureDirectory() {
        let fm = FileManager.default
        if !fm.fileExists(atPath: directoryURL.path) {
            try? fm.createDirectory(at: directoryURL, withIntermediateDirectories: true)
        }
        var resourceValues = URLResourceValues()
        resourceValues.isExcludedFromBackup = true
        var dir = directoryURL
        try? dir.setResourceValues(resourceValues)
    }

    /// Saves JPEG bytes atomically into the private queue directory with background-readable file protection.
    @discardableResult
    func enqueue(jpegData: Data) -> PendingPhoto? {
        ioQueue.sync {
            ensureDirectory()
            pruneIfNeededLocked()

            let now = Date()
            let ms = Int64(now.timeIntervalSince1970 * 1000)
            let shortId = UUID().uuidString.prefix(8)
            let id = "\(ms)_\(shortId)"
            let fileURL = directoryURL.appendingPathComponent("\(id).jpg")

            do {
                try jpegData.write(to: fileURL, options: [.atomic, .completeFileProtectionUntilFirstUserAuthentication])
                var rv = URLResourceValues()
                rv.isExcludedFromBackup = true
                var mutableURL = fileURL
                try? mutableURL.setResourceValues(rv)
                return PendingPhoto(
                    id: id,
                    fileURL: fileURL,
                    createdAt: now,
                    fileSizeBytes: Int64(jpegData.count)
                )
            } catch {
                return nil
            }
        }
    }

    /// Returns all pending photos sorted in FIFO (oldest-first) shooting order.
    func listAll() -> [PendingPhoto] {
        ioQueue.sync {
            listAllLocked()
        }
    }

    func count() -> Int {
        listAll().count
    }

    func item(forId id: String) -> PendingPhoto? {
        ioQueue.sync {
            let url = directoryURL.appendingPathComponent("\(id).jpg")
            guard FileManager.default.fileExists(atPath: url.path) else { return nil }
            let attrs = try? FileManager.default.attributesOfItem(atPath: url.path)
            let size = (attrs?[.size] as? NSNumber)?.int64Value ?? 0
            let created = (attrs?[.creationDate] as? Date) ?? Date()
            return PendingPhoto(id: id, fileURL: url, createdAt: created, fileSizeBytes: size)
        }
    }

    func remove(id: String) {
        ioQueue.sync {
            let url = directoryURL.appendingPathComponent("\(id).jpg")
            try? FileManager.default.removeItem(at: url)
        }
    }

    func remove(fileURL: URL) {
        ioQueue.sync {
            try? FileManager.default.removeItem(at: fileURL)
        }
    }

    func clearAll() {
        ioQueue.sync {
            let items = listAllLocked()
            for item in items {
                try? FileManager.default.removeItem(at: item.fileURL)
            }
        }
    }

    func latestThumbnail(maxDimension: CGFloat = 120) -> UIImage? {
        let items = listAll()
        guard let latest = items.last else { return nil }
        return Self.makeFastThumbnail(fromFileURL: latest.fileURL, maxDimension: maxDimension)
    }

    static func makeFastThumbnail(fromFileURL url: URL, maxDimension: CGFloat = 120) -> UIImage? {
        guard let src = CGImageSourceCreateWithURL(url as CFURL, nil) else { return nil }
        return thumbnailFromSource(src, maxDimension: maxDimension)
    }

    static func makeFastThumbnail(fromData data: Data, maxDimension: CGFloat = 120) -> UIImage? {
        guard let src = CGImageSourceCreateWithData(data as CFData, nil) else { return nil }
        return thumbnailFromSource(src, maxDimension: maxDimension)
    }

    private static func thumbnailFromSource(_ src: CGImageSource, maxDimension: CGFloat) -> UIImage? {
        let opts: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceThumbnailMaxPixelSize: Int(maxDimension)
        ]
        guard let cg = CGImageSourceCreateThumbnailAtIndex(src, 0, opts as CFDictionary) else { return nil }
        return UIImage(cgImage: cg)
    }

    private func listAllLocked() -> [PendingPhoto] {
        ensureDirectory()
        let fm = FileManager.default
        guard let urls = try? fm.contentsOfDirectory(
            at: directoryURL,
            includingPropertiesForKeys: [.creationDateKey, .fileSizeKey],
            options: [.skipsHiddenFiles]
        ) else {
            return []
        }

        let photos: [PendingPhoto] = urls.compactMap { url in
            guard url.pathExtension.lowercased() == "jpg" else { return nil }
            let rv = try? url.resourceValues(forKeys: [.creationDateKey, .fileSizeKey])
            let id = url.deletingPathExtension().lastPathComponent
            let created = rv?.creationDate ?? Date()
            let size = Int64(rv?.fileSize ?? 0)
            return PendingPhoto(id: id, fileURL: url, createdAt: created, fileSizeBytes: size)
        }

        // Filename starts with unix-ms timestamp so lexicographical order == exact shooting order
        return photos.sorted { $0.id < $1.id }
    }

    private func pruneIfNeededLocked() {
        let items = listAllLocked()
        if items.count >= maxPendingCount {
            let overflow = items.count - maxPendingCount + 1
            for item in items.prefix(overflow) {
                try? FileManager.default.removeItem(at: item.fileURL)
            }
        }
    }
}
