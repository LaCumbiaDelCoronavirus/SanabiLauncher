using System;
using System.IO;
using System.Net.Http.Headers;
using System.Text;
using Serilog;

namespace SS14.Launcher.Models.SanabiDownload;

/// <summary>
///     One HTTP response kept on disk, along with the ETag needed to ask the server whether it's still current.
/// </summary>
internal sealed class SanabiHttpCache(string path)
{
    public sealed record Entry(EntityTagHeaderValue ETag, byte[] Body);

    public Entry? Load()
    {
        try
        {
            if (!File.Exists(path))
                return null;

            // First line is the ETag, the rest is the body.
            var content = File.ReadAllBytes(path);
            var separator = Array.IndexOf(content, (byte)'\n');
            if (separator < 0 || !EntityTagHeaderValue.TryParse(Encoding.ASCII.GetString(content, 0, separator), out var tag))
                return null;

            return new Entry(tag, content[(separator + 1)..]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning(e, "Couldn't read {Path}", path);
            return null;
        }
    }

    public void Save(EntityTagHeaderValue tag, byte[] body)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            // Replaced in one go, so getting killed halfway can't leave a broken entry.
            var temporaryPath = path + ".new";
            File.WriteAllBytes(temporaryPath, [..Encoding.ASCII.GetBytes($"{tag}\n"), ..body]);
            File.Move(temporaryPath, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning(e, "Couldn't write {Path}", path);
        }
    }
}
