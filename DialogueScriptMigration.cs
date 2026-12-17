using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace CLIBSTool;

public sealed class DialogueScriptMigration
{
    private static readonly Regex Section = new(
        @"^\uFEFF?#### File \d+: (?<name>\w+) ####[^\n]*\n(?<body>.*?)(?=^###### End ######)",
        RegexOptions.Multiline | RegexOptions.Singleline);

    // Keep comments, raw glyph references and literal angle brackets in the text.
    private static readonly Regex Marker = new(
        @"#(?!\d)[^\r\n]*|<[^<>\[\r\n]+>|■|▲|●\[(\d+)\]|<\[(\d+,\d+,\d+)\]|>");

    private readonly Func<char, char[], char[], ushort> findChar;
    private readonly char[] codePage;
    private readonly char[] originalCodePage;
    private readonly string directory;

    private DialogueScriptMigration(string script, Func<char, char[], char[], ushort> findChar)
    {
        this.findChar = findChar;
        string folder = Path.GetDirectoryName(script);
        bool nested = folder != "Script";
        string id = nested ? Path.GetFileName(folder) : Path.GetFileName(script).Split('.')[0];
        string archive = nested ? Path.GetFileNameWithoutExtension(script) : "none";
        directory = nested ? Path.Combine("DATA3", id, archive) : Path.Combine("DATA3", id);
        codePage = CodePage.GetCodePage(int.Parse(id), archive);
        originalCodePage = CodePage.GetCodePage(int.Parse(id), archive, "origin");
    }

    public static void ApplyMigration(TrackedFiles tracked, Func<char, char[], char[], ushort> findChar)
    {
        string[] squares = Directory.GetFiles("DATA3", "Squares.txt", SearchOption.AllDirectories);
        if (squares.Length == 0)
            return;

        var changes = new Dictionary<string, string>();
        var unmatched = new HashSet<string>(squares, StringComparer.OrdinalIgnoreCase);
        var utf8 = new UTF8Encoding(false, true);
        var scripts = Directory.EnumerateFiles("Script", "*.msg.txt")
            .Concat(Directory.EnumerateFiles("Script", "*.ar.txt", SearchOption.AllDirectories));
        foreach (string script in scripts)
        {
            // Preserve the BOM (if present), line endings and all text outside the markers.
            string before = utf8.GetString(File.ReadAllBytes(script));
            var migration = new DialogueScriptMigration(script, findChar);
            unmatched.Remove(Path.Combine(migration.directory, "Squares.txt"));
            string after = migration.ConvertScript(script, before);
            if (after != before)
                changes.Add(script, after);
        }

        if (unmatched.Count > 0)
            throw new InvalidDataException($"No script found for {unmatched.First()}.");

        // Validate every script before committing any changes. Remove the migration markers last.
        foreach (string script in changes.Keys)
            tracked.MarkPending(script);
        tracked.Save();
        foreach (var (script, text) in changes)
        {
            string temporary = Path.Combine(Path.GetDirectoryName(script), Path.GetRandomFileName());
            try
            {
                File.WriteAllText(temporary, text);
                File.Move(temporary, script, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        foreach (string path in squares)
            File.Delete(path);
        Console.WriteLine($"DialogueScriptMigration: converted {changes.Count} scripts.");
    }

    private string ConvertScript(string script, string text)
    {
        string path = Path.Combine(directory, "Squares.txt");
        var records = new Dictionary<string, string>();
        if (File.Exists(path))
        {
            using var reader = File.OpenText(path);
            while (reader.ReadLine() is string line)
            {
                if (line.Length == 0)
                    continue;
                if (!line.StartsWith('<') || !line.EndsWith('>') || reader.ReadLine() is not string bytes ||
                    !records.TryAdd(line[1..^1], bytes))
                    throw new InvalidDataException($"Invalid record in {path}: {line}");
            }
        }

        string result = Section.Replace(text, section =>
        {
            string name = section.Groups["name"].Value;
            string body = section.Groups["body"].Value;
            try
            {
                records.Remove(name, out string record);
                string converted = ConvertEntry(name, body, record ?? "");
                return section.Value[..(section.Length - body.Length)] + converted;
            }
            catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException or NotSupportedException)
            {
                throw new InvalidDataException($"{script}, entry {name}: {ex.Message}", ex);
            }
        });
        if (records.Count > 0)
            throw new InvalidDataException($"{script}: Missing section for square record {records.Keys.First()}.");
        return result;
    }

    private string ConvertEntry(string name, string body, string record)
    {
        var chunks = new Queue<byte[]>();
        foreach (string group in record.Split('[', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!group.EndsWith(".]"))
                throw new InvalidDataException($"Malformed square [{group}");
            byte[] bytes = group[..^2].Split('.').Select(byte.Parse).ToArray();
            if (bytes.Length < 2 || bytes.Length % 2 != 0)
                throw new InvalidDataException($"Invalid square length [{group}");
            chunks.Enqueue(bytes);
        }

        // Old DumpText sometimes captured only part of a command, or swallowed the next word.
        bool split = chunks.Any(bytes => bytes.Length != 2 + 2 * bytes[0]);
        ReadOnlySpan<byte> source = split ? File.ReadAllBytes(Path.Combine(directory, name)) : [];
        string newline = body.Contains("\r\n") ? "\r\n" : "\n";
        var result = new StringBuilder();
        int cursor = 0;
        while (Marker.Match(body, cursor) is { Success: true } marker)
        {
            result.Append(body, cursor, marker.Index - cursor);
            cursor = marker.Index + marker.Length;
            switch (marker.Value[0])
            {
                case '■':
                    if (!chunks.TryDequeue(out byte[] chunk))
                        throw new InvalidDataException($"Extra square at position {marker.Index}.");
                    if (split)
                    {
                        while (source.Length >= 2 && !source.StartsWith(chunk))
                            source = source[2..];
                        if (source.Length < chunk.Length)
                            throw new InvalidDataException($"Cannot locate square {Convert.ToHexString(chunk)} in DATA3.");
                    }
                    int consumed = AppendSquare(result, chunk, chunks, body, ref cursor, newline, source);
                    if (split)
                        source = source[consumed..];
                    break;
                case '▲':
                    result.Append('{').Append(nameof(DialogueCommand.ReeseName)).Append('}');
                    break;
                case '●':
                    result.Append('{').Append(nameof(DialogueCommand.Pause)).Append(':').Append(ushort.Parse(marker.Groups[1].Value)).Append('}');
                    break;
                case '>':
                    result.Append('{').Append(nameof(DialogueCommand.ResetColor)).Append('}');
                    break;
                case '<' when marker.Groups[2].Success:
                    var rgb = marker.Groups[2].Value.Split(',').Select(ushort.Parse);
                    result.Append('{').Append(nameof(DialogueCommand.Color)).Append(':').AppendJoin(',', rgb).Append('}');
                    break;
                default:
                    result.Append(marker.Value);
                    break;
            }
        }
        if (chunks.Count != 0)
            throw new InvalidDataException($"Missing {chunks.Count} square(s).");
        return result.Append(body, cursor, body.Length - cursor).ToString();
    }

    private int AppendSquare(StringBuilder result, byte[] chunk, Queue<byte[]> chunks,
        string body, ref int cursor, string newline, ReadOnlySpan<byte> source)
    {
        int offset = 0;
        while (offset < chunk.Length)
        {
            ushort word = BinaryPrimitives.ReadUInt16LittleEndian(chunk.AsSpan(offset));
            if (word < 0x8000)
            {
                if (word < codePage.Length)
                    result.Append(codePage[word]);
                else if (word < originalCodePage.Length)
                    result.Append(originalCodePage[word]);
                else
                    result.Append('<').Append(word).Append('>');
                offset += 2;
                continue;
            }

            int length = 2 + 2 * (word & 0xFF);
            int end = offset + length;
            while (chunk.Length < end)
            {
                if (cursor >= body.Length)
                    throw new InvalidDataException($"Incomplete command {word:X4}.");
                // An argument can itself look like a command, e.g. B402 0054 9900.
                byte[] next;
                if (body[cursor] == '■' && chunks.Count > 0)
                    next = chunks.Dequeue();
                else
                    next = BitConverter.GetBytes(findChar(body[cursor], codePage, originalCodePage));
                if (!source[chunk.Length..].StartsWith(next))
                    throw new InvalidDataException($"Unexpected parameter for {word:X4} at position {cursor}: {body[cursor]}");
                chunk = [.. chunk, .. next];
                cursor++;
            }
            var command = (DialogueCommand)word;
            if (command == DialogueCommand.EndPage)
                result.Append(newline).Append("-----------------------").Append(newline);
            else if (command == DialogueCommand.NewLine)
                result.Append(newline);
            else if (Enum.IsDefined(command))
            {
                result.Append('{').Append(command.ToString());
                for (int i = offset + 2; i < end; i += 2)
                {
                    result.Append(i == offset + 2 ? ':' : ',');
                    result.Append(BinaryPrimitives.ReadUInt16LittleEndian(chunk.AsSpan(i)));
                }
                result.Append('}');
            }
            else
                result.Append("{Raw:").Append(Convert.ToHexString(chunk, offset, length)).Append('}');
            offset = end;
        }
        return offset;
    }
}
