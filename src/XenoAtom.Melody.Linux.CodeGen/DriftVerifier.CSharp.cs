namespace XenoAtom.Melody.Linux.CodeGen;

public static partial class DriftVerifier
{
    private static ParsedCSharpSyscalls ParseCSharpSyscalls(string content, string filePath, List<DriftMismatch> mismatches)
    {
        var parsed = new ParsedCSharpSyscalls();
        try
        {
            var reader = new SourceSyntax.Reader(SourceSyntax.Tokenize(content, out _));
            if (reader.Match("#")) reader.Expect("nullable", "enable");
            if (reader.Match("using")) reader.Expect("System", ";");
            reader.Expect("namespace", "XenoAtom", ".", "Melody", ".", "Linux", ";", "public", "enum", "LinuxSyscallId", "{");
            int ordinal = 0;
            while (!reader.Match("}"))
            {
                string? doc = reader.Current.Documentation;
                string name = reader.Identifier();
                if (reader.Match("="))
                {
                    int value = SourceSyntax.Integer(reader.Until(","), native: false);
                    if (value != ordinal) throw new InvalidDataException($"Unexpected enum value for '{name}': {value}, expected {ordinal}.");
                }
                if (!parsed.EnumMembers.TryAdd(name, doc)) throw new InvalidDataException($"Duplicate enum member '{name}'.");
                parsed.EnumOrder.Add(name);
                ordinal++;
                if (!reader.Match(",")) { reader.Expect("}"); break; }
            }

            reader.Expect("public", "static", "class", "SyscallNumbers", "{");
            var sections = new HashSet<string>(StringComparer.Ordinal);
            while (!reader.Match("}"))
            {
                bool isPublic = reader.Match("public");
                if (!isPublic) reader.Expect("private");
                reader.Expect("static");
                if (reader.Match("class"))
                {
                    string name = reader.Identifier();
                    if (!isPublic || name is not ("X64" or "Arm64") || !sections.Add(name))
                        throw new InvalidDataException($"Unexpected or duplicate constant class '{name}'.");
                    var constants = name == "X64" ? parsed.X64Constants : parsed.Arm64Constants;
                    reader.Expect("{");
                    while (!reader.Match("}"))
                    {
                        string? doc = reader.Current.Documentation;
                        reader.Expect("public", "const", "int");
                        string symbol = reader.Identifier();
                        reader.Expect("=");
                        int value = SourceSyntax.Integer(reader.Until(";"), native: false);
                        reader.Expect(";");
                        string? kernelName = doc?.StartsWith("__NR_", StringComparison.Ordinal) == true ? doc[5..] : null;
                        if (!constants.TryAdd(symbol, new ParsedCSharpConst(symbol, value, kernelName)))
                            throw new InvalidDataException($"Duplicate syscall constant '{name}.{symbol}'.");
                    }
                }
                else
                {
                    reader.Expect("int");
                    string method = reader.Identifier();
                    reader.Expect("(", "LinuxSyscallId", "syscall");
                    bool architectureParameter = reader.Match(",");
                    if (architectureParameter) reader.Expect("LinuxArchitecture", "architecture");
                    reader.Expect(")");
                    string key = method + (architectureParameter ? "(architecture)" : "");
                    if (!sections.Add(key)) throw new InvalidDataException($"Duplicate method '{key}'.");
                    if (method == "GetNumber" && isPublic)
                    {
                        bool block = !reader.Match("=>");
                        if (block) reader.Expect("{", "return");
                        if (architectureParameter)
                        {
                            reader.Expect("architecture", "switch", "{");
                            var dispatch = new HashSet<string>(StringComparer.Ordinal);
                            while (!reader.Match("}"))
                            {
                                if (reader.Match("_"))
                                {
                                    if (!dispatch.Add("_")) throw new InvalidDataException("Duplicate architecture default.");
                                    reader.Expect("=>");
                                    ReadThrow(reader, "PlatformNotSupportedException", ",");
                                }
                                else
                                {
                                    reader.Expect("LinuxArchitecture", ".");
                                    string arch = reader.Identifier();
                                    if (arch is not ("X64" or "Arm64") || !dispatch.Add(arch))
                                        throw new InvalidDataException($"Unexpected architecture dispatch '{arch}'.");
                                    reader.Expect("=>", arch == "X64" ? "GetX64" : "GetArm64", "(", "syscall", ")");
                                }
                                if (!reader.Match(",")) { reader.Expect("}"); break; }
                            }
                            if (dispatch.Count != 3) throw new InvalidDataException("Missing architecture dispatch arm.");
                        }
                        else
                        {
                            reader.Expect("GetNumber", "(", "syscall", ",", "LinuxRuntimeInfo", ".", "CurrentArchitecture", ")");
                        }
                        reader.Expect(";");
                        if (block) reader.Expect("}");
                    }
                    else if (method is "GetX64" or "GetArm64" && !isPublic && !architectureParameter)
                    {
                        var arms = method == "GetX64" ? parsed.GetX64SwitchArms : parsed.GetArm64SwitchArms;
                        bool block = !reader.Match("=>");
                        if (block) reader.Expect("{");
                        bool statementSwitch = block && reader.Match("switch");
                        if (statementSwitch) reader.Expect("(", "syscall", ")");
                        else
                        {
                            if (block) reader.Expect("return");
                            reader.Expect("syscall", "switch");
                        }
                        ReadSyscallSwitch(reader, arms, statementSwitch);
                        if (!statementSwitch) reader.Expect(";");
                        if (block) reader.Expect("}");
                    }
                    else throw new InvalidDataException($"Unexpected method '{key}'.");
                }
            }
            if (!reader.End) throw new InvalidDataException($"Unexpected trailing source '{reader.Current.Text}'.");
            if (!sections.SetEquals(["X64", "Arm64", "GetX64", "GetArm64", "GetNumber", "GetNumber(architecture)"]))
                throw new InvalidDataException("Missing required syscall class or dispatcher.");
        }
        catch (InvalidDataException ex)
        {
            mismatches.Add(new DriftMismatch(filePath, "common", "C# source", "supported, complete syscall declarations",
                "invalid or unsupported syntax", ex.Message));
        }
        return parsed;
    }

    private static void ReadSyscallSwitch(SourceSyntax.Reader reader, Dictionary<string, string> arms, bool statement)
    {
        reader.Expect("{");
        bool hasDefault = false;
        while (!reader.Match("}"))
        {
            if (reader.Match(statement ? "default" : "_"))
            {
                if (hasDefault) throw new InvalidDataException("Duplicate syscall switch default.");
                hasDefault = true;
                reader.Expect(statement ? ":" : "=>");
                ReadThrow(reader, "ArgumentOutOfRangeException", statement ? ";" : ",");
                if (statement) reader.Expect(";");
            }
            else
            {
                if (statement) reader.Expect("case");
                reader.Expect("LinuxSyscallId", ".");
                string symbol = reader.Identifier();
                reader.Expect(statement ? ":" : "=>");
                if (statement) reader.Expect("return");
                string targetClass = reader.Identifier();
                reader.Expect(".");
                string target = reader.Identifier();
                if (!arms.TryAdd(symbol, $"{targetClass}.{target}"))
                    throw new InvalidDataException($"Duplicate syscall switch arm '{symbol}'.");
                if (statement) reader.Expect(";");
            }
            if (!statement && !reader.Match(",")) { reader.Expect("}"); break; }
        }
        if (!hasDefault) throw new InvalidDataException("Missing throwing syscall switch default.");
    }

    private static void ReadThrow(SourceSyntax.Reader reader, string exceptionType, string delimiter)
    {
        reader.Expect("throw", "new", exceptionType, "(");
        int depth = 1;
        while (depth != 0)
        {
            string token = reader.Take();
            if (token == "(") depth++;
            else if (token == ")") depth--;
            else if (token is ";" or "{" or "}") throw new InvalidDataException("Unsupported exception constructor expression.");
        }
        if (reader.Current.Text != delimiter && reader.Current.Text != "}")
            throw new InvalidDataException("Unsupported expression after exception constructor.");
    }
}
