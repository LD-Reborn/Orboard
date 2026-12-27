using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Orboard.Modules.HomeCloud.Models;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Gemeinsame Titel-, Eigen-Titel- und Versionslogik für Browser und MCP.</summary>
public static class NoteText
{
    private static readonly Regex ListPrefix = new(
        @"^(?:[#>\-*+\s]|\d+[.)]\s|\[[ xX]\]\s)+",
        RegexOptions.CultureInvariant);

    private static readonly Regex InlineMarks = new(
        @"\*\*|~~|==",
        RegexOptions.CultureInvariant);

    public static string TitleFromBody(string? body)
    {
        var normalized = (body ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        var line = normalized.Split('\n').FirstOrDefault() ?? "";
        var title = ListPrefix.Replace(InlineMarks.Replace(line + " ", ""), "").Trim();
        if (title.EnumerateRunes().Count() > 60)
        {
            var shortened = new StringBuilder();
            foreach (var rune in title.EnumerateRunes().Take(60))
            {
                shortened.Append(rune.ToString());
            }

            title = shortened.ToString() + "…";
        }

        return title.Length == 0 && line.Length > 0 ? "Ohne Titel" : title;
    }

    public static string OwnTitle(Note note)
    {
        ArgumentNullException.ThrowIfNull(note);
        if (string.Equals(note.Title, "Postit", StringComparison.OrdinalIgnoreCase))
        {
            return note.Title;
        }

        return string.Equals(note.Title, TitleFromBody(note.Body), StringComparison.Ordinal)
            ? ""
            : note.Title;
    }

    public static void WithBody(Note note, string? body)
    {
        ArgumentNullException.ThrowIfNull(note);
        var ownTitle = OwnTitle(note);
        note.Body = body ?? "";
        if (ownTitle.Length == 0 &&
            !string.Equals(note.Title, "Postit", StringComparison.OrdinalIgnoreCase))
        {
            note.Title = TitleFromBody(note.Body);
        }
    }

    public static string Base(Note note)
    {
        ArgumentNullException.ThrowIfNull(note);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(note.Title + "\0" + note.Body));
        return Convert.ToHexString(hash[..8]).ToLowerInvariant();
    }
}
