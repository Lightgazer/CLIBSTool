using System.Text;
using System.Text.RegularExpressions;

namespace CLIBSTool;

public static class ShortChapterName
{
    private const int OriginalEntryCount = 4168;
    private const int MissionCount = 15;
    private const int HeaderSize = 16;
    private const int EntrySize = 12;
    private const int OriginalFontOffset = HeaderSize + OriginalEntryCount * EntrySize;
    private const int PayloadAlignment = 64;
    private const int TitleWidth = 70; // Estimated title space after the chapter and mission type.
    private const string GeneratedComment = "# Do not edit. Generated automatically.";

    public sealed record Target(string Archive, string Directory, string Script);

    private static readonly Target[] Targets =
    [
        new(
            Archive: Path.Combine("pDATA3", "549"),
            Directory: Path.Combine("DATA3", "549"),
            Script: "549.msg.txt"
        ),
        new(
            Archive: Path.Combine("cDATA3", "14", "sysfont.ar"),
            Directory: Path.Combine("DATA3", "14", "sysfont.ar"),
            Script: Path.Combine("14", "sysfont.ar.txt")
        )
    ];

    private static readonly string[] Names = Enumerable.Range(1, MissionCount)
        .Select(index => $"mission_s{index:000}").ToArray();

    private static readonly Regex MissionSection = new(
        @"^(?<header>#### File \d+: (?<name>mission(?:_s)?\d{3}) ####)\r?\n" +
        @"(?<body>(?:(?!#### File |###### End ######)[^\n]*\n)*)###### End ######(?=\r?$)", RegexOptions.Multiline);

    private sealed record Patch(int Offset, byte[] Original, byte[] Replacement);

    private static readonly Patch[] ElfPatches =
    [
        new(0x003B0BF4, new byte[10], "mission_s\0"u8.ToArray()),
        new(0x0023CC40, [0x30, 0x0A, 0x63, 0x24], [0xF4, 0x0A, 0x63, 0x24]),
        new(0x0023D06C, [0x30, 0x0A, 0x08, 0x25], [0xF4, 0x0A, 0x08, 0x25])
    ];

    public static void ApplyMigration(TrackedFiles tracked)
    {
        var archives = Targets.Select(target => (target, bytes: MigrateArchive(target.Archive)))
            .Where(result => result.bytes != null).ToArray();
        var elf = MigrateElf(Config.SlpsPath);

        // The normal script import creates loose files for the archive entries.
        foreach (var target in Targets)
            foreach (string name in Names)
                tracked.RegisterPending(Path.Combine(target.Directory, name));

        if (archives.Length > 0)
        {
            foreach (var (target, _) in archives)
                tracked.MarkPending(Path.Combine("Script", target.Script));
            tracked.Save();
        }

        foreach (var (target, bytes) in archives)
        {
            WriteReplacement(target.Archive, bytes);
            Console.WriteLine($"ShortChapterName: migrated {target.Archive}");
        }
        if (elf != null)
        {
            WriteReplacement(Config.SlpsPath, elf);
            Console.WriteLine($"ShortChapterName: patched {Config.SlpsPath}");
        }
    }

    private static byte[] MigrateElf(string path)
    {
        var bytes = File.ReadAllBytes(path);
        bool changed = false;
        foreach (var patch in ElfPatches)
        {
            if (bytes.Length < patch.Offset + patch.Original.Length)
                throw new InvalidDataException($"{path} is too short for ShortChapterName at 0x{patch.Offset:X}.");
            var current = bytes.AsSpan(patch.Offset, patch.Original.Length);
            if (current.SequenceEqual(patch.Replacement))
                continue;
            if (!current.SequenceEqual(patch.Original))
                throw new InvalidDataException($"Unexpected bytes in {path} at 0x{patch.Offset:X} for ShortChapterName.");
            patch.Replacement.AsSpan().CopyTo(current);
            changed = true;
        }
        return changed ? bytes : null;
    }

    private sealed record ArchiveEntry(int EncodedOffset, int Size, uint Hash)
    {
        public int Offset => EncodedOffset >> 1;
    }

    private static byte[] MigrateArchive(string path)
    {
        var bytes = File.ReadAllBytes(path);
        using var reader = new BinaryReader(new MemoryStream(bytes));
        if (reader.ReadUInt32() != 0x43524154)
            throw new InvalidDataException($"Not a TARC archive: {path}");
        int count = reader.ReadInt32();
        if (count != OriginalEntryCount && count != OriginalEntryCount + MissionCount)
            throw new InvalidDataException($"Unexpected TARC entry count {count} in {path} for ShortChapterName.");

        int nameTable = reader.ReadInt32();
        int tableEnd = HeaderSize + count * EntrySize;
        if (tableEnd > nameTable || nameTable >= bytes.Length)
            throw new InvalidDataException($"Invalid TARC table offsets in {path}.");

        reader.BaseStream.Position = HeaderSize;
        var orderedEntries = new List<ArchiveEntry>(count);
        var entries = new Dictionary<string, ArchiveEntry>(StringComparer.Ordinal);
        int nameOffset = nameTable;
        for (int i = 0; i < count; i++)
        {
            var entry = new ArchiveEntry(reader.ReadInt32(), reader.ReadInt32(), reader.ReadUInt32());
            int end = Array.IndexOf(bytes, (byte)0, nameOffset);
            if (end < 0 || entry.Offset < tableEnd || entry.Offset > nameTable ||
                entry.Size < 0 || entry.Size > nameTable - entry.Offset)
                throw new InvalidDataException($"Invalid TARC entry {i + 1} in {path}.");
            var name = Encoding.UTF8.GetString(bytes, nameOffset, end - nameOffset);
            if (!entries.TryAdd(name, entry))
                throw new InvalidDataException($"Duplicate TARC entry {name} in {path}.");
            orderedEntries.Add(entry);
            nameOffset = end + 1;
        }

        if (count == OriginalEntryCount + MissionCount)
        {
            foreach (string name in Names)
            {
                if (!entries.TryGetValue(name, out var entry) || entry.Hash != TarcNameHash(Encoding.ASCII.GetBytes(name)))
                    throw new InvalidDataException($"Missing or invalid migrated entry {name} in {path}.");
            }
            // Early migrations moved font.ttx by 180 bytes. Preserve its original alignment on retry.
            if (!entries.TryGetValue("font.ttx", out var font) || font != orderedEntries[0])
                throw new InvalidDataException($"Unexpected font layout in {path} for ShortChapterName.");
            int padding = PayloadPadding(font.Offset, OriginalFontOffset);
            return padding == 0 ? null : AddPayloadPadding(bytes, orderedEntries, tableEnd, nameTable, padding);
        }

        var hashes = new HashSet<uint>(orderedEntries.Select(entry => entry.Hash));
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        int tableGrowth = MissionCount * EntrySize;
        int payloadShift = tableGrowth + PayloadPadding(tableGrowth, 0);
        writer.Write(bytes, 0, HeaderSize);
        foreach (var entry in orderedEntries)
            WriteEntry(writer, entry.EncodedOffset + 2 * payloadShift, entry.Size, entry.Hash);

        // Move the original payloads together, preserving their bytes, flags, and alignment.
        int newEntryTable = (int)output.Position;
        output.Position += payloadShift;
        writer.Write(bytes, tableEnd, nameTable - tableEnd);
        for (int i = 0; i < MissionCount; i++)
        {
            string name = Names[i];
            uint hash = TarcNameHash(Encoding.ASCII.GetBytes(name));
            if (entries.ContainsKey(name) || !hashes.Add(hash) ||
                !entries.TryGetValue($"mission{i + 1:000}", out var fullTitle))
                throw new InvalidDataException($"Cannot add {name} to {path}: missing full title or conflicting name or hash.");

            int payloadOffset = (int)output.Position;
            writer.Write(bytes, fullTitle.Offset, fullTitle.Size);
            writer.Write(new byte[4 - fullTitle.Size % 4]);
            long nextPayload = output.Position;
            output.Position = newEntryTable + i * EntrySize;
            WriteEntry(writer, (payloadOffset << 1) | (fullTitle.EncodedOffset & 1), fullTitle.Size, hash);
            output.Position = nextPayload;
        }

        int newNameTable = (int)output.Position;
        writer.Write(bytes, nameTable, nameOffset - nameTable);
        foreach (string name in Names)
        {
            writer.Write(Encoding.ASCII.GetBytes(name));
            writer.Write((byte)0);
        }
        writer.Write(bytes, nameOffset, bytes.Length - nameOffset);
        output.Position = 4;
        writer.Write(count + MissionCount);
        writer.Write(newNameTable);
        return output.ToArray();
    }

    private static byte[] AddPayloadPadding(byte[] bytes, List<ArchiveEntry> entries, int tableEnd, int nameTable, int padding)
    {
        using var output = new MemoryStream(bytes.Length + padding);
        using var writer = new BinaryWriter(output);
        writer.Write(bytes, 0, HeaderSize);
        foreach (var entry in entries)
            WriteEntry(writer, entry.EncodedOffset + 2 * padding, entry.Size, entry.Hash);
        writer.Write(new byte[padding]);
        writer.Write(bytes, tableEnd, bytes.Length - tableEnd);
        output.Position = 8;
        writer.Write(nameTable + padding);
        return output.ToArray();
    }

    public static bool PreservesPayloadAlignment(string archive) =>
        archive == Path.Combine("pDATA3", "14") || Targets.Any(target => target.Archive == archive);

    public static int PayloadPadding(long position, int originalOffset) =>
        (int)((originalOffset - position) & (PayloadAlignment - 1));

    private static void WriteEntry(BinaryWriter writer, int encodedOffset, int size, uint hash)
    {
        writer.Write(encodedOffset);
        writer.Write(size);
        writer.Write(hash);
    }

    private static uint TarcNameHash(ReadOnlySpan<byte> name)
    {
        if (name.Length <= 4)
        {
            uint packed = 0;
            foreach (byte b in name)
                packed = (packed << 8) | b;
            return packed & 0x07FFFFFFu;
        }

        uint hash = (uint)name.Length;
        foreach (byte b in name)
        {
            hash ^= (uint)b << 8;
            for (int bit = 0; bit < 8; bit++)
            {
                hash <<= 1;
                if ((hash & 0x04000000u) != 0)
                    hash ^= 0x1201u;
            }
        }
        return hash & 0x07FFFFFFu;
    }

    public static IEnumerable<Target> GetTargetsForScripts(List<string> scripts) =>
        Targets.Where(target => scripts.Contains(target.Script));

    public static void UpdateScript(Target target, Func<char, char[], char[], ushort> findChar)
    {
        string scriptPath = Path.Combine("Script", target.Script);
        string originalScript = Encoding.UTF8.GetString(File.ReadAllBytes(scriptPath));
        string newline = originalScript.Contains("\r\n") ? "\r\n" : "\n";
        // This table contains the advances produced by ApplySourceFont for the game font.
        byte[] widths = File.ReadAllBytes(Path.Combine("DATA3", "549", "fontsize.dat"));
        char[] codePage = CodePage.GetCodePage(549, mode: "import");
        char[] originalCodePage = CodePage.GetCodePage(549, mode: "origin");
        ushort dot = findChar('.', codePage, originalCodePage);
        if (dot >= widths.Length || widths[dot] * 3 > TitleWidth)
            throw new InvalidDataException("The 549 font cannot fit the chapter-title ellipsis.");
        var fullTitles = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in MissionSection.Matches(originalScript))
        {
            string name = match.Groups["name"].Value;
            if (name.StartsWith("mission_s", StringComparison.Ordinal))
                continue;
            var lines = match.Groups["body"].Value.TrimEnd('\r', '\n').Split('\n')
                .Where(line => !line.StartsWith('#')).Select(line => line.Split('#', 2)[0].Trim()).ToArray();
            if (lines.Length != 1 || lines[0].Length == 0 || lines[0].IndexOfAny(['■', '▲', '●', '<', '>']) >= 0)
                throw new InvalidDataException($"Expected a single line of plain title text for {name} in {scriptPath}.");
            if (!fullTitles.TryAdd(name, lines[0]))
                throw new InvalidDataException($"Duplicate full title {name} in {scriptPath}.");
        }

        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < MissionCount; i++)
        {
            string fullName = $"mission{i + 1:000}";
            if (!fullTitles.TryGetValue(fullName, out string title))
                throw new InvalidDataException($"Missing full title {fullName} in {scriptPath}.");
            var advances = new int[title.Length];
            for (int j = 0; j < title.Length; j++)
            {
                ushort glyph = findChar(title[j], codePage, originalCodePage);
                if (glyph >= widths.Length)
                    throw new InvalidDataException($"Glyph 0x{glyph:X4} for {fullName} in {scriptPath} has no chapter-title width.");
                advances[j] = widths[glyph];
            }

            if (advances.Sum() > TitleWidth)
            {
                int remaining = TitleWidth - 3 * widths[dot];
                int length = 0;
                while (length < advances.Length && advances[length] <= remaining)
                    remaining -= advances[length++];
                title = title[..length].TrimEnd() + "...";
            }
            titles.Add(Names[i], title);
        }

        string Section(string header, string title) =>
            string.Join(newline, header, GeneratedComment, title, "###### End ######");

        var updatedNames = new HashSet<string>(StringComparer.Ordinal);
        string script = MissionSection.Replace(originalScript, match =>
        {
            string name = match.Groups["name"].Value;
            if (!titles.TryGetValue(name, out var title))
                return match.Value;
            if (!updatedNames.Add(name))
                throw new InvalidDataException($"Duplicate generated entry {name} in {scriptPath}.");
            return Section(match.Groups["header"].Value, title);
        });

        var additions = Names.Select((name, index) => (name, number: OriginalEntryCount + index + 1))
            .Where(entry => !updatedNames.Contains(entry.name))
            .Select(entry => Section($"#### File {entry.number}: {entry.name} ####", titles[entry.name])).ToArray();
        if (additions.Length > 0)
        {
            int end = script.TrimEnd('\r', '\n').Length;
            script = script[..end] + newline + newline + string.Join(newline + newline, additions) + script[end..];
        }
        if (script != originalScript)
        {
            if (Encoding.UTF8.GetString(File.ReadAllBytes(scriptPath)) != originalScript)
                throw new IOException($"{scriptPath} changed while generating the short chapter titles. Pack again.");
            WriteReplacement(scriptPath, Encoding.UTF8.GetBytes(script));
        }
        Console.WriteLine($"ShortChapterName: generated {MissionCount} titles for {target.Archive}");
    }

    private static void WriteReplacement(string path, byte[] bytes)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(path) ?? "", Path.GetRandomFileName());
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}
