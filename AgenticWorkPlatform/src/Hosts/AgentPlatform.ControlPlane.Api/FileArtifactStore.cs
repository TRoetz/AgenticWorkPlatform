using AgentPlatform.Evidence.Domain;

/// <summary>
/// Content-addressed artifact store on the local disk; verifies hashes on read so tampering is detected.
/// Blob layout: &lt;root&gt;/&lt;sha256&gt; - the artifact name is display metadata carried by the ref, not the path.
/// </summary>
public sealed class FileArtifactStore : IArtifactStore
{
    private readonly string _root;

    public FileArtifactStore(string root)
    {
        _root = root;
        Directory.CreateDirectory(root);
    }

    public async Task<ArtifactRef> PutAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        var hash = ContentHash.Sha256(content.Span);
        // The hash carries a "sha256:" algorithm prefix; a colon would name an NTFS alternate data stream.
        var path = Path.Combine(_root, hash.Replace(':', '_'));
        if (!File.Exists(path))
        {
            // Unique temp name per call: concurrent puts of identical content share the final path
            // and would collide on a fixed temp name.
            var temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "." + Path.GetRandomFileName() + ".tmp");
            try
            {
                await File.WriteAllBytesAsync(temp, content.ToArray(), cancellationToken).ConfigureAwait(false);
                File.Move(temp, path, overwrite: true);
            }
            catch
            {
                try
                {
                    File.Delete(temp);
                }
                catch (IOException)
                {
                    // Best-effort cleanup; the write/move failure is what the caller needs to see.
                }

                throw;
            }
        }

        return new ArtifactRef($"file://{hash}/{name}", hash, content.Length);
    }

    public async Task<byte[]?> GetAsync(ArtifactRef reference, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var path = Path.Combine(_root, reference.ContentHash.Replace(':', '_'));
        if (!File.Exists(path))
        {
            return null;
        }

        var data = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        return ContentHash.Sha256(data) == reference.ContentHash ? data : null;
    }
}