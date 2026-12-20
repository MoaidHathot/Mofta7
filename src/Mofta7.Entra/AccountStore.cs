using System.Text.Json;
using Azure.Identity;

namespace Mofta7.Entra;

/// <summary>Inputs to a host's deterministic, application-owned protected cache name.</summary>
public sealed record EntraCacheIdentity(TokenTarget Target, string Application, Uri AuthorityHost, Guid TenantId,
    Guid ClientId, Uri RedirectUri)
{
    internal static void ValidateName(string name)
    {
        if (name is not { Length: >= 1 and <= 160 } || !char.IsAsciiLetterOrDigit(name[0]) ||
            !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException("Use a cache identifier of up to 160 ASCII letters, digits, hyphens or underscores starting with a letter or digit.", nameof(name));
    }
}

/// <summary>Local account-selection metadata, never bearer or refresh tokens. Replace the previous selection atomically.</summary>
public interface IEntraAccountStore
{
    AuthenticationRecord? Read(string cacheName, CancellationToken cancellationToken);
    ValueTask WriteAsync(string cacheName, AuthenticationRecord record, CancellationToken cancellationToken);
}

public sealed class FileEntraAccountStore(string directory) : IEntraAccountStore
{
    private readonly string _root = Path.GetFullPath(directory);

    private string FileName(string name)
    {
        EntraCacheIdentity.ValidateName(name);
        return Path.Combine(_root, name + ".account.json");
    }

    public AuthenticationRecord? Read(string cacheName, CancellationToken cancellationToken = default)
    {
        var path = FileName(cacheName);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            // The SDK's HomeAccountId getter assumes a non-null account ID was present.
            if (stream.Length is 0 or > 65536) return null;
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("homeAccountId", out var home) || home.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(home.GetString()) ||
                doc.RootElement.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1)) return null;
            stream.Position = 0;
            return AuthenticationRecord.Deserialize(stream, cancellationToken);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException
            or FormatException or InvalidOperationException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    public async ValueTask WriteAsync(string cacheName, AuthenticationRecord record, CancellationToken cancellationToken = default)
    {
        var path = FileName(cacheName);
        cancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_root);
        else Directory.CreateDirectory(_root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(tmp, options))
                await record.SerializeAsync(stream, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tmp, path, overwrite: true);
        }
        finally { File.Delete(tmp); }
    }
}
