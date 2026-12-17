using System.Buffers.Binary;
using System.Text;

public sealed partial class MainWindow
{
    private List<string> DumpText(FileInfo file, char[] code_page, char[] original_code_page)
    {
        var script = new List<string>();
        var scene = new Scene();
        var text = new StringBuilder();
        ReadOnlySpan<byte> data = File.ReadAllBytes(file.FullName);

        while (!data.IsEmpty)
        {
            if (data.Length < 2)
                throw new InvalidDataException($"Incomplete text word at the end of {file.FullName}.");

            ushort word = BinaryPrimitives.ReadUInt16LittleEndian(data);
            // character
            if (word < 0x8000)
            {
                if (word < code_page.Length)
                    text.Append(code_page[word]);
                else if (word < original_code_page.Length)
                    text.Append(original_code_page[word]);
                else
                    text.Append('<').Append(word).Append('>');
                data = data[2..];
                continue;
            }

            // command
            // The low byte counts parameter words, even for unrecognized commands.
            int command_length = 2 + 2 * (word & 0xFF);
            if (data.Length < command_length)
                throw new InvalidDataException($"Truncated command {word:X4} in {file.FullName}.");

            ReadOnlySpan<byte> command = data[..command_length];
            data = data[command_length..];
            var commandType = (DialogueCommand)word;
            switch (commandType)
            {
                case DialogueCommand.EndPage:
                    if (scene.Active)
                        script.Add($"#{scene.Window}; Size: {scene.GetSize()}; {scene.GetActor()}");
                    script.Add(text.ToString());
                    script.Add("-----------------------");
                    text.Clear();
                    continue;
                case DialogueCommand.NewLine:
                    text.Append("\r\n");
                    continue;
                case DialogueCommand.Upper:
                    scene.Window = "Upper Window";
                    break;
                case DialogueCommand.Lower:
                    scene.Window = "Lower Window";
                    break;
                case DialogueCommand.Width:
                    scene.SetSize(BinaryPrimitives.ReadUInt16LittleEndian(command[2..]));
                    break;
                case DialogueCommand.Speaker:
                    scene.SetActor(BinaryPrimitives.ReadUInt16LittleEndian(command[2..]));
                    break;
            }

            if (!Enum.IsDefined(commandType))
            {
                text.Append("{Raw:").Append(Convert.ToHexString(command)).Append('}');
                continue;
            }

            text.Append('{').Append(commandType.ToString());
            for (int offset = 2; offset < command_length; offset += 2)
            {
                text.Append(offset == 2 ? ':' : ',');
                text.Append(BinaryPrimitives.ReadUInt16LittleEndian(command[offset..]));
            }
            text.Append('}');
        }

        if (text.Length > 0)
            script.Add(text.ToString());
        return script;
    }

    private void ScriptMaker(string script_dir, string out_txt)
    {
        StreamWriter writer = new StreamWriter((Stream)new FileStream(out_txt, FileMode.Create));
        DirectoryInfo info = new DirectoryInfo(script_dir);
        FileInfo[] files = info.GetFiles().OrderBy(p => p.CreationTime).ToArray();
        string[] num = script_dir.Split(System.IO.Path.DirectorySeparatorChar);
        int code_page_num = Int32.Parse(num[1]);
        string code_page_name = num.Length == 3 ? num[2] : "none";
        char[] code_page = CodePage.GetCodePage(code_page_num, code_page_name);
        char[] original_code_page = CodePage.GetCodePage(code_page_num, code_page_name, "origin");
        int index = 0;
        foreach (FileInfo file in files)
        {
            index++;
            if (file.Extension == "")
            {
                List<string> script_list = DumpText(file, code_page, original_code_page);
                string line = "#### File " + index + ": " + file.Name + " ####";
                if (script_list.Count > 0)
                {
                    if (script_list.Count == 1 && script_list[0] == "\r\n")
                        continue;
                    writer.WriteLine(line);
                    for (int index2 = 0; index2 < script_list.Count; ++index2)
                    {
                        writer.Write(script_list[index2]);
                        writer.WriteLine();
                    }
                    writer.WriteLine("###### End ######");
                    writer.WriteLine();
                }
            }
        }
        writer.Flush();
        writer.Close();
    }
}

class Scene
{
    ushort upper_actor;
    ushort lower_actor;
    ushort upper_size;
    ushort lower_size;
    public string Window = "Lower Window";  //message appears in lower window by default
    public bool Active = false;

    public void SetSize(ushort size)
    {
        if (Window == "Upper Window")
            upper_size = size;
        else
            lower_size = size;
    }

    public string GetSize()
    {
        if (Window == "Upper Window")
            return upper_size.ToString();
        return lower_size.ToString();
    }

    public void SetActor(ushort id)
    {
        Active = true;
        if (Window == "Upper Window")
            upper_actor = id;
        else //"Lower Window"
            lower_actor = id;
    }

    public string GetActor()
    {
        if (Window == "Upper Window")
            return Cast.GetActorById(upper_actor);
        return Cast.GetActorById(lower_actor);
    }
}

static class Cast
{
    static string[] actors;
    static Cast()
    {
        if (File.Exists("faces.txt"))
            actors = File.ReadAllLines("faces.txt");
        else
            actors = new string[1568];
    }

    public static string GetActorById(ushort id)
    {
        return actors[id];
    }
}

