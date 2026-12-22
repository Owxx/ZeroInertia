using System.IO;
using System.Text;

namespace SystemOptimizer.Core.Tweaks;

/// <summary>
/// Adds and removes one marked entry in the hosts file. The bytes are read as Latin-1, which maps every byte to
/// one character and back, so the file's own encoding and every line this app did not write stay unchanged.
/// </summary>
internal static class HostsFileEdit
{
    internal const string Entry = "127.0.0.1 telemetry.microsoft.com";
    internal const string BlockStart = "# BEGIN Zero Inertia hosts entry";
    internal const string BlockEnd = "# END Zero Inertia hosts entry";
    // Marks that the file had no final line break, so removal can restore it exactly.
    private const string NoFinalBreak = " (no final line break before)";
    private const string FirewallBlockStart = "# BEGIN ZeroInertia Telemetry Block"; // owned by NetworkService
    private const string FirewallBlockEnd = "# END ZeroInertia Telemetry Block";
    private const long MaxBytes = 10 * 1024 * 1024;

    internal static bool HasEntry(string text) => Lines(text).Any(line => line.Trim() == Entry);
    internal static bool HasOwnBlock(string text) => Lines(text).Any(line => line.StartsWith(BlockStart, StringComparison.Ordinal));

    internal static string Add(string text)
    {
        if (HasEntry(text)) return text;
        text = Remove(text);
        string newline = text.Contains("\r\n") || !text.Contains('\n') ? "\r\n" : "\n";
        bool noFinalBreak = text.Length > 0 && !text.EndsWith('\n');
        return text + (noFinalBreak ? newline : "") +
            BlockStart + (noFinalBreak ? NoFinalBreak : "") + newline + Entry + newline + BlockEnd + newline;
    }

    /// <summary>
    /// Removes this app's block, the unmarked line older versions wrote, and entries an old bug glued onto the end
    /// of someone else's line. That line itself is kept.
    /// </summary>
    internal static string Remove(string text)
    {
        var result = new StringBuilder(text.Length);
        bool inFirewallBlock = false;
        bool dropFinalBreak = false;
        foreach (string line in Lines(text))
        {
            string content = line.TrimEnd('\r', '\n');
            string trimmed = content.Trim();
            if (trimmed == FirewallBlockStart) inFirewallBlock = true;
            else if (trimmed == FirewallBlockEnd) inFirewallBlock = false;

            if (inFirewallBlock) result.Append(line);
            else if (content.StartsWith(BlockStart, StringComparison.Ordinal))
                dropFinalBreak = content.EndsWith(NoFinalBreak, StringComparison.Ordinal);
            else if (content == BlockEnd || trimmed == Entry) { }
            else if (IsGlued(content))
                result.Append(content, 0, content.Length - Entry.Length).Append(line, content.Length, line.Length - content.Length);
            else
            {
                result.Append(line);
                dropFinalBreak = false; // Something follows our block, so the line break is needed.
            }
        }

        if (dropFinalBreak && result.Length > 0 && result[^1] == '\n')
            result.Length -= result.Length > 1 && result[^2] == '\r' ? 2 : 1;
        return result.ToString();
    }

    // A person separates entries with a space or comments one out with '#'. Only the old bug wrote it straight after text.
    private static bool IsGlued(string content) =>
        content.Length > Entry.Length && content.EndsWith(Entry, StringComparison.Ordinal) &&
        content[^(Entry.Length + 1)] is not ('#' or ' ' or '\t');

    private static IEnumerable<string> Lines(string text)
    {
        for (int start = 0; start < text.Length;)
        {
            int end = text.IndexOf('\n', start);
            end = end < 0 ? text.Length : end + 1;
            yield return text[start..end];
            start = end;
        }
    }

    internal static string Read(string path)
    {
        if (new FileInfo(path).Length > MaxBytes)
            throw new InvalidOperationException("The hosts file is larger than 10 MB. It was not changed.");
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..])
            throw new InvalidOperationException("The hosts file is saved as UTF-16, which Windows cannot read as a hosts file. It was not changed.");
        return Encoding.Latin1.GetString(bytes);
    }

    /// <summary>Writes the text and checks that it stayed. Puts the original back when writing stops partway.</summary>
    internal static void Write(string path, string original, string updated)
    {
        if (updated == original) return;
        try { File.WriteAllBytes(path, Encoding.Latin1.GetBytes(updated)); }
        catch (IOException)
        {
            File.WriteAllBytes(path, Encoding.Latin1.GetBytes(original));
            throw;
        }
        if (Read(path) != updated)
            throw new InvalidOperationException("The hosts file change was not kept. Security software may have reverted it.");
    }
}