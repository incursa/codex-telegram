using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Incursa.Codex.Telegram.Services;

internal interface IRuntimeDistribution
{
    Task<Version> LatestAsync(CancellationToken token);
    Task InstallAsync(Version version, string directory, CancellationToken token);
}

// Use the same native package as the official npm wrapper. Never execute an
// installer, a lifecycle hook, or a URL supplied by metadata or a chat.
internal sealed class RuntimeDistribution(HttpClient http) : IRuntimeDistribution
{
    private const string Registry = "https://registry.npmjs.org/@openai%2fcodex/";
    private const int MaxArchiveBytes = 384 * 1024 * 1024;

    public async Task<Version> LatestAsync(CancellationToken token)
    {
        using JsonDocument document = await ReadAsync("latest", token);
        string? value = document.RootElement.GetProperty("version").GetString();
        return Version.TryParse(value, out Version? version) && version.Build >= 0
            && version.Revision < 0 && version.ToString() == value
            ? version : throw new InvalidDataException();
    }

    public async Task InstallAsync(Version version, string directory, CancellationToken token)
    {
        string platform = OperatingSystem.IsWindows() ? "win32" : OperatingSystem.IsLinux() ? "linux"
            : OperatingSystem.IsMacOS() ? "darwin" : throw new PlatformNotSupportedException();
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => throw new PlatformNotSupportedException(),
        };
        string package = $"{version}-{platform}-{arch}";
        using JsonDocument document = await ReadAsync(package, token);
        JsonElement root = document.RootElement;
        string? integrity = root.GetProperty("dist").GetProperty("integrity").GetString();
        if (root.GetProperty("version").GetString() != package
            || integrity?.StartsWith("sha512-", StringComparison.Ordinal) != true)
        {
            throw new InvalidDataException();
        }

        string url = $"https://registry.npmjs.org/@openai/codex/-/codex-{package}.tgz";
        using HttpResponseMessage response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using Stream input = await response.Content.ReadAsStreamAsync(token);
        await using FileStream archive = new(Path.Combine(directory, "package.tgz"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        byte[] buffer = new byte[81920];
        int count;
        while ((count = await input.ReadAsync(buffer, token)) != 0)
        {
            if (archive.Length + count > MaxArchiveBytes)
            {
                throw new InvalidDataException();
            }

            await archive.WriteAsync(buffer.AsMemory(0, count), token);
        }

        archive.Position = 0;
        byte[] digest = await SHA512.HashDataAsync(archive, token);
        if (!digest.AsSpan().SequenceEqual(Convert.FromBase64String(integrity[7..])))
        {
            throw new InvalidDataException();
        }

        archive.Position = 0;
        using GZipStream gzip = new(archive, CompressionMode.Decompress);
        using TarReader reader = new(gzip);
        long remaining = 1024L * 1024 * 1024;
        int entries = 0;
        while (await reader.GetNextEntryAsync(cancellationToken: token) is { } entry)
        {
            if (++entries > 4096 || entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                || entry.Length > remaining || !entry.Name.StartsWith("package/", StringComparison.Ordinal)
                || entry.Name.Contains('\\') || entry.Name.Contains(':')
                || entry.Name.Split('/').Any(part => part is "." or ".." or ""))
            {
                throw new InvalidDataException();
            }

            remaining -= entry.Length;
            string path = Path.GetFullPath(entry.Name, directory);
            if (!path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new InvalidDataException();
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await entry.ExtractToFileAsync(path, overwrite: false, token);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | (entry.Mode & UnixFileMode.UserExecute));
            }
        }
    }

    private async Task<JsonDocument> ReadAsync(string tag, CancellationToken token)
    {
        using HttpResponseMessage response = await http.GetAsync(Registry + tag, token);
        response.EnsureSuccessStatusCode();
        JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        if (document.RootElement.GetProperty("name").GetString() != "@openai/codex")
        {
            document.Dispose();
            throw new InvalidDataException();
        }

        return document;
    }
}
