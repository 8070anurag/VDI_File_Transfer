using System.Text.Json;

namespace VdiFileTransfer.Core.Transfer;

/// <summary>
/// Persisted manifest file that tracks the state of an in-progress transfer.
/// Written to disk alongside the temp file; used to resume after disconnection.
/// 
/// File format: JSON, stored as {transferId}.vdiresume
/// </summary>
public sealed class ResumeManifest
{
    /// <summary>
    /// Transfer identifier.
    /// </summary>
    public Guid TransferId { get; set; }

    /// <summary>
    /// Original file name.
    /// </summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>
    /// Total file size in bytes.
    /// </summary>
    public long TotalFileSize { get; set; }

    /// <summary>
    /// Expected SHA-256 hash of the complete file.
    /// </summary>
    public string ExpectedSha256Hash { get; set; } = string.Empty;

    /// <summary>
    /// Path to the temp file where received chunks are being written.
    /// </summary>
    public string TempFilePath { get; set; } = string.Empty;

    /// <summary>
    /// Intended final destination path.
    /// </summary>
    public string DestinationPath { get; set; } = string.Empty;

    /// <summary>
    /// Sequence number of the last successfully written chunk.
    /// -1 if no chunks have been written yet.
    /// </summary>
    public long LastCompletedSequence { get; set; } = -1;

    /// <summary>
    /// Total bytes written to the temp file so far.
    /// </summary>
    public long BytesWritten { get; set; }

    /// <summary>
    /// Chunk size used for this transfer.
    /// </summary>
    public int ChunkSize { get; set; }

    /// <summary>
    /// SHA-256 hash of the partial file (up to BytesWritten).
    /// Used to verify the temp file integrity before resuming.
    /// </summary>
    public string PartialFileHash { get; set; } = string.Empty;

    /// <summary>
    /// When the transfer was started (UTC).
    /// </summary>
    public DateTime StartedUtc { get; set; }

    /// <summary>
    /// When the manifest was last updated (UTC).
    /// </summary>
    public DateTime LastUpdatedUtc { get; set; }

    /// <summary>
    /// Direction of the transfer.
    /// </summary>
    public string Direction { get; set; } = string.Empty;

    // ─── Persistence ──────────────────────────────────────────────

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>
    /// Gets the manifest file path for a given transfer in a directory.
    /// </summary>
    public static string GetManifestPath(string directory, Guid transferId)
    {
        return Path.Combine(directory,
            $"{transferId:N}{Protocol.ProtocolConstants.ResumeManifestExtension}");
    }

    /// <summary>
    /// Saves this manifest to disk.
    /// </summary>
    public async Task SaveAsync(string directory)
    {
        LastUpdatedUtc = DateTime.UtcNow;
        var path = GetManifestPath(directory, TransferId);

        Directory.CreateDirectory(directory);

        var json = JsonSerializer.Serialize(this, JsonOptions);
        await File.WriteAllTextAsync(path, json);
    }

    /// <summary>
    /// Loads a manifest from disk. Returns null if not found.
    /// </summary>
    public static async Task<ResumeManifest?> LoadAsync(string directory, Guid transferId)
    {
        var path = GetManifestPath(directory, transferId);
        if (!File.Exists(path)) return null;

        try
        {
            var json = await File.ReadAllTextAsync(path);
            return JsonSerializer.Deserialize<ResumeManifest>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Finds all resume manifests in a directory.
    /// </summary>
    public static async Task<List<ResumeManifest>> FindAllAsync(string directory)
    {
        var manifests = new List<ResumeManifest>();
        if (!Directory.Exists(directory)) return manifests;

        var files = Directory.GetFiles(directory,
            $"*{Protocol.ProtocolConstants.ResumeManifestExtension}");

        foreach (var file in files)
        {
            try
            {
                var json = await File.ReadAllTextAsync(file);
                var manifest = JsonSerializer.Deserialize<ResumeManifest>(json, JsonOptions);
                if (manifest != null) manifests.Add(manifest);
            }
            catch
            {
                // Skip corrupted manifests
            }
        }

        return manifests;
    }

    /// <summary>
    /// Deletes this manifest file and its associated temp file.
    /// Called after a transfer completes successfully or is explicitly cancelled.
    /// </summary>
    public void Cleanup(string directory)
    {
        var manifestPath = GetManifestPath(directory, TransferId);
        try { if (File.Exists(manifestPath)) File.Delete(manifestPath); } catch { }
        try { if (File.Exists(TempFilePath)) File.Delete(TempFilePath); } catch { }
    }
}
