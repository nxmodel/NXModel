using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace NXModel;

internal static class BinaryPseudocode
{
    private const int ReadLimit = 4 * 1024 * 1024;
    private const int TextLimit = 256 * 1024;

    public static bool RecognizesHeader(ReadOnlySpan<byte> header) =>
        ShaderOffset(header) >= 0 || IsIcu(header);

    private static int ShaderOffset(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith("DXBC"u8)) return 0;
        if (header.StartsWith("NXBC"u8) && header.Length >= 40 && header[36..].StartsWith("DXBC"u8))
            return 36;
        return -1;
    }

    private static bool IsIcu(ReadOnlySpan<byte> header) =>
        header.Length >= 24 && header[2] == 0xDA && header[3] == 0x27 && header[12..16].SequenceEqual("CmnD"u8);
    public static string? TryRead(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            var data = new byte[(int)Math.Min(file.Length, ReadLimit)];
            file.ReadExactly(data);

            int shaderOffset = ShaderOffset(data);
            if (shaderOffset >= 0)
                return DescribeShader(data, shaderOffset);
            return IsIcu(data) ? DescribeIcu(data, file.Length) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException)
        {
            return null;
        }
    }

    private static string? DescribeShader(ReadOnlySpan<byte> asset, int offset)
    {
        if (asset.Length - offset < 32 || !asset.Slice(offset, 4).SequenceEqual("DXBC"u8))
            return null;

        var container = asset[offset..];
        var size = BinaryPrimitives.ReadUInt32LittleEndian(container[24..]);
        var chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(container[28..]);
        if (size < 32 || size > container.Length || chunkCount > (size - 32) / 4)
            return null;

        int tableEnd = 32 + (int)chunkCount * 4;
        bool hasDxil = false;
        for (int i = 32; i < tableEnd; i += 4)
        {
            var chunkOffset = BinaryPrimitives.ReadUInt32LittleEndian(container[i..]);
            if (size < 8 || chunkOffset < tableEnd || chunkOffset > size - 8)
                return null;
            var chunk = container[(int)chunkOffset..];
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (chunkSize > size - chunkOffset - 8)
                return null;
            hasDxil |= chunk[..4].SequenceEqual("DXIL"u8);
        }

        if (hasDxil)
            return null;

        var assembly = Disassemble(container[..(int)size].ToArray());
        if (string.IsNullOrWhiteSpace(assembly)) return null;
        var title = offset != 0 ? "// NeoX shader cache (NXBC)\n" : "// Direct3D shader (DXBC)\n";
        return title + "// Register-level pseudocode. Untranslated instructions retain their assembly form.\n\n"
            + FormatShaderInstructions(assembly);
    }

    private static string FormatShaderInstructions(string assembly)
    {
        var result = new StringBuilder();
        using var lines = new StringReader(assembly);
        while (lines.ReadLine() is { } line)
        {
            if (result.Length + line.Length > TextLimit)
            {
                result.AppendLine("// Preview limited to 256 KiB.");
                break;
            }

            var text = line.Trim();
            int split = text.IndexOf(' ');
            if (split < 0 || text.StartsWith("//", StringComparison.Ordinal))
            {
                var statement = text switch
                {
                    "ret" => "return;",
                    "loop" => "loop {",
                    "else" => "} else {",
                    "endloop" or "endif" => "}",
                    "break" => "break;",
                    "continue" => "continue;",
                    _ => null,
                };
                if (statement is null) result.AppendLine(line);
                else result.Append(' ', line.Length - line.TrimStart().Length).AppendLine(statement);
                continue;
            }

            var opcode = text[..split];
            bool saturated = opcode.EndsWith("_sat", StringComparison.Ordinal);
            var operation = saturated ? opcode[..^4] : opcode;
            if (operation.StartsWith("dcl_", StringComparison.Ordinal))
            {
                result.Append("// ").AppendLine(line);
                continue;
            }

            var operands = SplitOperands(text[(split + 1)..]);
            if (operation is "if_z" or "if_nz")
            {
                var comparison = operation == "if_z" ? "==" : "!=";
                result.Append(' ', line.Length - line.TrimStart().Length)
                    .AppendLine($"if ({operands[0]} {comparison} 0) {{");
                continue;
            }

            string? expression = operands.Count switch
            {
                2 => operation switch
                {
                    "mov" => operands[1],
                    "rcp" => $"1 / ({operands[1]})",
                    "exp" => $"exp2({operands[1]})",
                    "log" => $"log2({operands[1]})",
                    "frc" => $"frac({operands[1]})",
                    "sqrt" or "rsq" => $"{operation}({operands[1]})",
                    _ => null,
                },
                3 => operation switch
                {
                    "add" => $"{operands[1]} + {operands[2]}",
                    "mul" => $"{operands[1]} * {operands[2]}",
                    "div" => $"{operands[1]} / {operands[2]}",
                    "min" or "max" => $"{operation}({operands[1]}, {operands[2]})",
                    "dp2" or "dp3" or "dp4" => $"dot{operation[2]}({operands[1]}, {operands[2]})",
                    _ => null,
                },
                4 when operation == "mad" => $"{operands[1]} * {operands[2]} + {operands[3]}",
                _ => null,
            };
            if (expression is null)
                result.Append("// ").AppendLine(line);
            else
                result.Append(' ', line.Length - line.TrimStart().Length).Append(operands[0]).Append(" = ")
                    .Append(saturated ? $"saturate({expression})" : expression).AppendLine(";");
        }
        return result.ToString();
    }

    private static List<string> SplitOperands(string text)
    {
        var operands = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '(' or '[':
                    depth++;
                    break;
                case ')' or ']':
                    depth--;
                    break;
                case ',' when depth == 0:
                    operands.Add(text[start..i].Trim());
                    start = i + 1;
                    break;
            }
        }
        operands.Add(text[start..].Trim());
        return operands;
    }

    private static string? DescribeIcu(ReadOnlySpan<byte> data, long fileSize)
    {
        bool bigEndian = data[8] != 0;
        var headerSize = bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(data) : BinaryPrimitives.ReadUInt16LittleEndian(data);
        if (headerSize < 24 || headerSize > data.Length - 4) return null;
        var table = data[headerSize..];
        uint count = ReadWord(table, bigEndian);
        if (count > (table.Length - 4) / 8) return null;

        var result = new StringBuilder("// ICU common-data package\n// Resource directory, with offsets relative to the start of the file.\n\n");
        result.AppendLine("package {")
            .AppendLine($"    size = {fileSize:N0};")
            .AppendLine($"    byte_order = {(bigEndian ? "big_endian" : "little_endian")};")
            .AppendLine($"    resource_count = {count};");
        int shown = (int)Math.Min(count, 160);
        for (int i = 0; i < shown; i++)
        {
            int entry = 4 + i * 8;
            uint nameOffset = ReadWord(table[entry..], bigEndian);
            uint payloadOffset = ReadWord(table[(entry + 4)..], bigEndian);
            if (nameOffset >= table.Length || (long)headerSize + payloadOffset >= fileSize) continue;
            var bytes = table[(int)nameOffset..];
            int end = bytes[..Math.Min(bytes.Length, 256)].IndexOf((byte)0);
            if (end < 0) continue;
            var name = System.Text.Json.JsonSerializer.Serialize(Encoding.ASCII.GetString(bytes[..end]));
            result.AppendLine($"    resource {name} at 0x{(long)headerSize + payloadOffset:X};");
        }
        if (shown < count) result.AppendLine("    // Additional resources omitted.");
        return result.AppendLine("}").ToString();
    }

    private static uint ReadWord(ReadOnlySpan<byte> bytes, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes);

    private static string? Disassemble(byte[] shader)
    {
        IShaderBlob? result = null;
        try
        {
            if (D3DDisassemble(shader, (nuint)shader.Length, 0, 0, out result) < 0 || result is null)
                return null;
            int size = (int)Math.Min(result.GetBufferSize(), (nuint)TextLimit);
            return Marshal.PtrToStringAnsi(result.GetBufferPointer(), size)?.TrimEnd('\0');
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
        finally
        {
            if (result is not null) Marshal.ReleaseComObject(result);
        }
    }

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DDisassemble(byte[] source, nuint size, uint flags, nint comments, out IShaderBlob? result);

    [ComImport, Guid("8BA5FB08-5195-40e2-AC58-0D989C3A0102"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShaderBlob
    {
        [PreserveSig] nint GetBufferPointer();
        [PreserveSig] nuint GetBufferSize();
    }
}
