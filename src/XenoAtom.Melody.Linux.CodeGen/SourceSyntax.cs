namespace XenoAtom.Melody.Linux.CodeGen;

// A deliberately bounded lexer, not a C/C# compiler. Unsupported syntax must produce drift,
// never a successful partial scan. Strings and comments cannot introduce declarations/braces.
internal static class SourceSyntax
{
    internal sealed record Token(string Text, string? Documentation = null);

    internal static List<Token> Tokenize(string source, out string withoutComments)
    {
        var tokens = new List<Token>();
        var cleaned = source.ToCharArray();
        string? documentation = null;
        var delimiters = new Stack<char>();
        for (int i = 0; i < source.Length;)
        {
            if (char.IsWhiteSpace(source[i]))
            {
                i++;
                continue;
            }

            int start = i;
            if (source.AsSpan(i).StartsWith("//") || source.AsSpan(i).StartsWith("/*"))
            {
                bool lineComment = source[i + 1] == '/';
                bool docComment = source.AsSpan(i).StartsWith("///");
                int end = lineComment ? source.IndexOf('\n', i) : source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0 && !lineComment)
                {
                    throw new InvalidDataException("Unterminated block comment.");
                }
                i = end < 0 ? source.Length : lineComment ? end : end + 2;
                if (docComment)
                {
                    string comment = source[start..i];
                    int tag = comment.IndexOf("<c>", StringComparison.Ordinal);
                    int close = tag < 0 ? -1 : comment.IndexOf("</c>", tag + 3, StringComparison.Ordinal);
                    if (close >= 0)
                    {
                        documentation = comment[(tag + 3)..close];
                    }
                }
                for (int j = start; j < i; j++)
                {
                    if (cleaned[j] is not '\n' and not '\r') cleaned[j] = ' ';
                }
                continue;
            }

            // Regular, verbatim and simple interpolated string literals. Raw strings and
            // interpolation with nested quoted expressions are outside the verified grammar.
            int quote = i;
            while (quote < source.Length && source[quote] is '$' or '@') quote++;
            if (quote < source.Length && source[quote] is '"' or '\'' && (quote == i || source[quote] == '"'))
            {
                char delimiter = source[quote];
                bool verbatim = source.AsSpan(i, quote - i).Contains('@');
                i = quote + 1;
                bool closed = false;
                while (i < source.Length)
                {
                    char c = source[i++];
                    if (c == delimiter)
                    {
                        if (verbatim && i < source.Length && source[i] == '"') { i++; continue; }
                        closed = true;
                        break;
                    }
                    if (!verbatim && c is '\r' or '\n')
                    {
                        throw new InvalidDataException("Newline in a quoted literal.");
                    }
                    if (!verbatim && c == '\\')
                    {
                        if (i == source.Length) break;
                        i++;
                    }
                }
                if (!closed) throw new InvalidDataException("Unterminated quoted literal.");
            }
            else if (char.IsAsciiLetterOrDigit(source[i]) || source[i] == '_')
            {
                while (i < source.Length && (char.IsAsciiLetterOrDigit(source[i]) || source[i] == '_')) i++;
            }
            else if (source.AsSpan(i).StartsWith("=>"))
            {
                i += 2;
            }
            else
            {
                char c = source[i++];
                if (c is '(' or '[' or '{') delimiters.Push(c);
                else if (c is ')' or ']' or '}')
                {
                    char expected = c == ')' ? '(' : c == ']' ? '[' : '{';
                    if (!delimiters.TryPop(out char opened) || opened != expected)
                    {
                        throw new InvalidDataException($"Unmatched delimiter '{c}'.");
                    }
                }
            }
            tokens.Add(new Token(source[start..i], documentation));
            documentation = null;
        }
        if (delimiters.Count != 0) throw new InvalidDataException("Unclosed source delimiter.");
        withoutComments = new string(cleaned);
        return tokens;
    }

    internal static int Integer(IReadOnlyList<Token> tokens, bool native)
    {
        int start = 0;
        int end = tokens.Count;
        while (end - start >= 2 && tokens[start].Text == "(" && tokens[end - 1].Text == ")")
        {
            start++;
            end--;
        }
        bool negative = start < end && tokens[start].Text == "-";
        if (start < end && tokens[start].Text is "-" or "+") start++;
        if (end - start != 1) throw new InvalidDataException("Expected a single integer literal.");

        string number = tokens[start].Text;
        if (number.Length == 0 || !char.IsAsciiDigit(number[0]))
            throw new InvalidDataException("Expected a numeric literal, not an identifier.");
        if (native)
        {
            int suffixStart = number.Length;
            while (suffixStart > 0 && number[suffixStart - 1] is 'u' or 'U' or 'l' or 'L') suffixStart--;
            string suffix = number[suffixStart..].ToLowerInvariant();
            if (suffix is not ("" or "u" or "l" or "ul" or "lu" or "ll" or "ull" or "llu"))
                throw new InvalidDataException("Unsupported C integer suffix.");
            number = number[..suffixStart];
        }
        else
        {
            if (number.EndsWith('_')) throw new InvalidDataException("Invalid integer separator.");
            number = number.Replace("_", "", StringComparison.Ordinal);
        }

        int radix = 10;
        if (number.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) { radix = 16; number = number[2..]; }
        else if (number.StartsWith("0b", StringComparison.OrdinalIgnoreCase)) { radix = 2; number = number[2..]; }
        else if (native && number.Length > 1 && number[0] == '0') radix = 8;
        if (number.Length == 0) throw new InvalidDataException("Empty integer literal.");

        long value = 0;
        long limit = negative ? -(long)int.MinValue : int.MaxValue;
        foreach (char c in number)
        {
            int digit = c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'f' ? c - 'a' + 10 :
                c is >= 'A' and <= 'F' ? c - 'A' + 10 : -1;
            if (digit < 0 || digit >= radix || value > (limit - digit) / radix)
                throw new InvalidDataException($"Invalid or overflowing integer literal '{tokens[start].Text}'.");
            value = value * radix + digit;
        }
        return (int)(negative ? -value : value);
    }

    internal sealed class Reader(List<Token> tokens)
    {
        private int _index;
        internal bool End => _index == tokens.Count;
        internal Token Current => !End ? tokens[_index] : new Token("<end>");
        internal string Take()
        {
            string value = Current.Text;
            if (End) throw new InvalidDataException("Unexpected end of source.");
            _index++;
            return value;
        }
        internal bool Match(string value)
        {
            if (Current.Text != value) return false;
            _index++;
            return true;
        }
        internal void Expect(params string[] values)
        {
            foreach (string value in values)
            {
                if (!Match(value)) throw new InvalidDataException($"Expected '{value}', found '{Current.Text}'.");
            }
        }
        internal string Identifier()
        {
            string value = Take();
            if (!SyscallTableParser.IsValidCIdentifier(value)) throw new InvalidDataException($"Invalid identifier '{value}'.");
            return value;
        }
        internal List<Token> Until(string delimiter)
        {
            var result = new List<Token>();
            while (!End && Current.Text != delimiter) result.Add(new Token(Take()));
            if (End) throw new InvalidDataException($"Missing '{delimiter}'.");
            return result;
        }
    }
}
