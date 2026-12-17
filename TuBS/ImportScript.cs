using System.Text.RegularExpressions;

public partial class MainWindow
{
    private static ushort FindChar(char ch, char[] code_page, char[] second_code_page)
    {
        ushort ret = FindChar(ch, code_page);
        if (ret == 10000) ret = FindChar(ch, second_code_page);
        if (ret == 10000) throw new NotSupportedException($"Unknown {ch} passed to {nameof(FindChar)}");
        return ret;
    }

    private static ushort FindChar(char ch, char[] code_page)
    {
        if (ch == 32) //space
            return FindChar((char)12288, code_page);

        for (ushort i = 0; i < code_page.Length; i++)
            if (ch == code_page[i])
                return i;
        return 10000;
    }

    private static readonly Dictionary<string, DialogueCommand> DialogueCommands =
        Enum.GetValues<DialogueCommand>().ToDictionary(command => command.ToString());

    private static void WriteDialogueCommand(BinaryWriter writer, string token)
    {
        string[] parts = token.Split(':', 2);
        string name = parts[0];
        if (name == "Raw" && parts.Length == 2)
        {
            byte[] bytes = Convert.FromHexString(parts[1]);
            // A raw token contains one complete little-endian header and its parameter words.
            if (bytes.Length < 2 || bytes[1] < 0x80 || bytes.Length != 2 + 2 * bytes[0])
                throw new InvalidDataException($"Invalid raw dialogue command {{{token}}}.");
            writer.Write(bytes);
            return;
        }

        if (!DialogueCommands.TryGetValue(name, out var command))
            throw new InvalidDataException($"Unknown dialogue command '{name}'.");

        string[] arguments = parts.Length == 2 ? parts[1].Split(',') : [];
        int expected = (ushort)command & 0xFF;
        if (arguments.Length != expected)
            throw new InvalidDataException($"{name} expects {expected} arguments, got {arguments.Length}.");

        writer.Write((ushort)command);
        foreach (string argument in arguments)
        {
            if (!ushort.TryParse(argument, out ushort value))
                throw new InvalidDataException($"Invalid 16-bit argument '{argument}' for {name}.");
            writer.Write(value);
        }
    }

    private static void WriteScriptLine(BinaryWriter writer, string line, char[] codePage, char[] originalCodePage)
    {
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (ch == '{')
            {
                int end = line.IndexOf('}', i + 1);
                if (end < 0)
                    throw new InvalidDataException($"Unclosed dialogue command at column {i + 1}.");
                WriteDialogueCommand(writer, line[(i + 1)..end]);
                i = end;
                continue;
            }
            if (ch == '}')
                throw new InvalidDataException($"Unexpected closing brace at column {i + 1}.");

            if (ch == '<')
            {
                int end = line.IndexOf('>', i + 1);
                if (end > i + 1 && line.AsSpan(i + 1, end - i - 1).IndexOfAnyExceptInRange('0', '9') < 0)
                {
                    if (!ushort.TryParse(line.AsSpan(i + 1, end - i - 1), out ushort glyph) || glyph >= 0x8000)
                        throw new InvalidDataException($"Invalid glyph reference {line[i..(end + 1)]}.");
                    writer.Write(glyph);
                    i = end;
                    continue;
                }
            }

            // Keep inline comments while allowing literal text such as "my #1 priority".
            if (ch == '#' && (i + 1 == line.Length || !char.IsAsciiDigit(line[i + 1])))
                break;
            writer.Write(FindChar(ch, codePage, originalCodePage));
        }
    }

    private List<string> ScriptReader(string script_file) //возвращает список родителей
    {
        string scriptPath = Path.Combine("Script", script_file);
        string directory = Path.GetDirectoryName(script_file);
        bool nested = !string.IsNullOrEmpty(directory);
        string parent = nested ? directory : script_file.Split('.')[0];
        string archive = nested ? Path.GetFileNameWithoutExtension(script_file) : "none";
        string dataPath = nested ? Path.Combine("DATA3", parent, archive) : Path.Combine("DATA3", parent);
        int number = int.Parse(parent);
        char[] codePage = CodePage.GetCodePage(number, archive, "import");
        char[] originalCodePage = CodePage.GetCodePage(number, archive, "origin");

        // Parse the whole script before replacing any entries in DATA3.
        var entries = new Dictionary<string, byte[]>();
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        string entry = null;
        bool pendingNewLine = false;
        int lineNumber = 0;
        foreach (string line in File.ReadLines(scriptPath))
        {
            lineNumber++;
            if (line.StartsWith("#### File "))
            {
                Match header = Regex.Match(line, @"^#### File \d+: (\w+) ####\s*$");
                if (!header.Success || entry != null)
                    throw new InvalidDataException($"{scriptPath}:{lineNumber}: Unexpected file header.");
                entry = header.Groups[1].Value;
                buffer.SetLength(0);
                pendingNewLine = false;
                continue;
            }
            if (entry == null)
                continue;
            if (Regex.IsMatch(line, @"^#+\s+End\s+#+\s*$"))
            {
                if (!entries.TryAdd(Path.Combine(dataPath, entry), buffer.ToArray()))
                    throw new InvalidDataException($"{scriptPath}:{lineNumber}: Duplicate entry {entry}.");
                entry = null;
                continue;
            }
            if (line.StartsWith('#'))
                continue;
            if (Regex.IsMatch(line, @"^-{8,}\s*$"))
            {
                writer.Write((ushort)DialogueCommand.EndPage);
                pendingNewLine = false;
                continue;
            }

            if (pendingNewLine)
                writer.Write((ushort)DialogueCommand.NewLine);
            try
            {
                WriteScriptLine(writer, line, codePage, originalCodePage);
            }
            catch (Exception ex) when (ex is InvalidDataException or FormatException or NotSupportedException)
            {
                throw new InvalidDataException($"{scriptPath}:{lineNumber} (entry {entry}): {ex.Message}", ex);
            }
            pendingNewLine = true;
        }
        if (entry != null)
            throw new InvalidDataException($"{scriptPath}: Missing end marker for entry {entry}.");

        foreach (var (path, bytes) in entries)
            File.WriteAllBytes(path, bytes);
        return entries.Keys.ToList();
    }
}

