using System.Text;

namespace MappingTheRealm.WorldTravel.GameData;

internal static class QuestScript
{
    internal static string[] EntrancePrompts(byte[]? script, IReadOnlySet<string> textKeys)
    {
        if (script is null) return [];
        try
        {
            var asking = ReadFunctions(script).Where(names => names.Contains("YesNo")).ToArray();
            var entrances = asking.Where(names => !names.Contains("CancelEventScene")).ToArray();
            if (entrances.Length == 0)
                entrances = asking.Where(names => names.Contains("Talk")).ToArray();
            return entrances.Select(names => names.SkipWhile(name => name != "YesNo").FirstOrDefault(textKeys.Contains))
                .OfType<string>().Distinct().ToArray();
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"[QuestScript] Could not read a quest script: {exception.Message}");
            return [];
        }
    }

    private static List<List<string>> ReadFunctions(byte[] script)
    {
        using var reader = new BinaryReader(new MemoryStream(script, writable: false));
        if (!reader.ReadBytes(5).AsSpan().SequenceEqual("\u001bLuaQ"u8))
            throw new InvalidDataException("This is not Lua 5.1 bytecode.");
        reader.ReadBytes(3);
        var wideLengths = reader.ReadByte() == 8;
        reader.ReadBytes(3);
        var functions = new List<List<string>>();
        ReadFunction();
        return functions;

        void ReadFunction()
        {
            ReadString();
            reader.ReadBytes(12);
            Skip(4);
            var names = new List<string>();
            functions.Add(names);
            for (var count = reader.ReadInt32(); count > 0; count--)
                switch (reader.ReadByte())
                {
                    case 0: break;
                    case 1: reader.ReadByte(); break;
                    case 3: reader.ReadDouble(); break;
                    case 4: names.Add(ReadString()); break;
                    default: throw new InvalidDataException("A constant has an unknown type.");
                }
            for (var count = reader.ReadInt32(); count > 0; count--) ReadFunction();
            Skip(4);
            for (var count = reader.ReadInt32(); count > 0; count--)
            {
                ReadString();
                reader.ReadBytes(8);
            }
            for (var count = reader.ReadInt32(); count > 0; count--) ReadString();
        }

        void Skip(int size) => reader.ReadBytes(checked(size * reader.ReadInt32()));

        string ReadString()
        {
            var length = wideLengths ? checked((int)reader.ReadInt64()) : reader.ReadInt32();
            return length == 0 ? string.Empty : Encoding.UTF8.GetString(reader.ReadBytes(length).AsSpan(..^1));
        }
    }
}
