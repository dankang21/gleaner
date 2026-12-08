namespace Gleaner.Util;

/// <summary>MIME types guessed from file name extensions, for display (the attachment list of the article viewer).</summary>
internal static class MimeTypes
{
    /// <summary>The type of an arbitrary binary file, used for unknown extensions.</summary>
    public const string Default = "application/octet-stream";

    private static readonly Dictionary<string, string> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".gif"] = "image/gif",
        [".bmp"] = "image/bmp",
        [".webp"] = "image/webp",
        [".tif"] = "image/tiff",
        [".tiff"] = "image/tiff",
        [".ico"] = "image/x-icon",
        [".txt"] = "text/plain",
        [".nfo"] = "text/plain",
        [".diz"] = "text/plain",
        [".sfv"] = "text/plain",
        [".md5"] = "text/plain",
        [".log"] = "text/plain",
        [".srt"] = "text/plain",
        [".md"] = "text/markdown",
        [".csv"] = "text/csv",
        [".htm"] = "text/html",
        [".html"] = "text/html",
        [".xml"] = "application/xml",
        [".nzb"] = "application/x-nzb",
        [".json"] = "application/json",
        [".pdf"] = "application/pdf",
        [".zip"] = "application/zip",
        [".rar"] = "application/vnd.rar",
        [".7z"] = "application/x-7z-compressed",
        [".gz"] = "application/gzip",
        [".tar"] = "application/x-tar",
        [".iso"] = "application/x-iso9660-image",
        [".eml"] = "message/rfc822",
        [".mp3"] = "audio/mpeg",
        [".flac"] = "audio/flac",
        [".ogg"] = "audio/ogg",
        [".wav"] = "audio/wav",
        [".mp4"] = "video/mp4",
        [".m4v"] = "video/mp4",
        [".mkv"] = "video/x-matroska",
        [".avi"] = "video/x-msvideo",
        [".mpg"] = "video/mpeg",
        [".mpeg"] = "video/mpeg",
        [".webm"] = "video/webm",
    };

    /// <summary>The MIME type for the extension of <paramref name="fileName"/>; <see cref="Default"/> when unknown.</summary>
    public static string FromFileName(string? fileName) =>
        ByExtension.TryGetValue(Path.GetExtension(fileName ?? ""), out var type) ? type : Default;
}
