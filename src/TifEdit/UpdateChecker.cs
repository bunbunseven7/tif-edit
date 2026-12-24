using System.IO;
using System.Text.Json;
using TifEdit.Core;

namespace TifEdit;

/// <summary>
/// 新しい版の確認。exe と同じ場所の TifEdit.settings.json の UpdateFolder（共有フォルダ）にある
/// version.txt（例: 0.2.0）が今の版より新しければ知らせる。
/// </summary>
public static class UpdateChecker
{
    public static (string version, string folder)? Check()
    {
        var settings = Path.Combine(AppContext.BaseDirectory, "TifEdit.settings.json");
        if (!File.Exists(settings)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(settings), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!doc.RootElement.TryGetProperty("UpdateFolder", out var f) || f.GetString() is not { Length: > 0 } folder) return null;
        var vf = Path.Combine(folder, "version.txt");
        if (!File.Exists(vf)) return null;
        var text = File.ReadAllText(vf).Trim();
        if (!Version.TryParse(text, out var latest) || !Version.TryParse(AppPaths.Version, out var current)) return null;
        return Normalize(latest) > Normalize(current) ? (text, folder) : null;
    }

    static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));
}
