using System.Globalization;

namespace FlyPatch.Lang;

/// <summary>Kinds of lexical tokens.</summary>
public enum TokenType
{
    Ident, String, Int, Float, Op, Dollar, At, Newline, Indent, Dedent, EOF
}

/// <summary>A single lexical token.</summary>
public class Token
{
    /// <summary>What kind of token this is.</summary>
    public TokenType Type;

    /// <summary>The token's text. For strings this is the unescaped content, for $/@ tokens it is the name without the sigil.</summary>
    public string Text;

    /// <summary>1-based source line.</summary>
    public int Line;

    /// <summary>1-based source column.</summary>
    public int Col;

    /// <summary>Line where the token ends (multi-line strings end on a later line).</summary>
    public int EndLine;

    /// <summary>1-based column just past the token's last character, on <see cref="EndLine"/>.</summary>
    public int EndCol;

    /// <summary>True if whitespace (or a line start) came directly before this token.</summary>
    public bool SpaceBefore;

    /// <summary>Integer value, for <see cref="TokenType.Int"/>.</summary>
    public long IntValue;

    /// <summary>Float value, for <see cref="TokenType.Float"/>.</summary>
    public double FloatValue;

    /// <summary>Returns true if this is the given operator.</summary>
    public bool IsOp(string op)
    {
        return Type == TokenType.Op && Text == op;
    }

    /// <summary>Returns true if this is the given bare identifier (or keyword).</summary>
    public bool IsIdent(string name)
    {
        return Type == TokenType.Ident && Text == name;
    }

    /// <summary>Human-readable description, for error messages.</summary>
    public string Describe()
    {
        return Type switch
        {
            TokenType.Newline => "end of line",
            TokenType.Indent => "indented block",
            TokenType.Dedent => "end of block",
            TokenType.EOF => "end of script",
            TokenType.String => $"string \"{Text}\"",
            TokenType.Dollar => $"'${Text}'",
            TokenType.At => $"'@{Text}'",
            _ => $"'{Text}'"
        };
    }
}

/// <summary>Converts FlyPatch source text into tokens, including Python-style indentation tokens.</summary>
public class Lexer(string source)
{
    /// <summary>Operators, longest first so that greedy matching works.</summary>
    public static readonly string[] Operators = ["->", "==", "!=", "<=", ">=", "~=", "//", "{", "}", "(", ")", "[", "]", ",", ":", ".", "=", "<", ">", "+", "-", "*", "/", "%", "~", "?", "|"];

    /// <summary>The full source text.</summary>
    public string Source = source.Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>Current read position.</summary>
    public int Pos = 0;

    /// <summary>Current 1-based line.</summary>
    public int Line = 1;

    /// <summary>Index in <see cref="Source"/> where the current line starts.</summary>
    public int LineStart = 0;

    /// <summary>Output tokens.</summary>
    public List<Token> Tokens = [];

    /// <summary>Stack of active indentation strings.</summary>
    public List<string> IndentStack = [""];

    /// <summary>How many brackets are currently open (newlines and indentation are ignored inside brackets).</summary>
    public int BracketDepth = 0;

    /// <summary>Longest script allowed, in characters: far above what any real one needs, so a pathological one can't use up the server's time or memory.</summary>
    public const int MaxLength = 1_000_000;

    /// <summary>The error for a script over <see cref="MaxLength"/>.</summary>
    public static FlyPatchException TooLongError()
    {
        return new FlyPatchException($"the script is too long (more than {MaxLength / 1_000_000} million characters)");
    }

    /// <summary>Lexes the whole source.</summary>
    public List<Token> Lex()
    {
        if (Source.Length > MaxLength)
        {
            throw TooLongError();
        }
        bool atLineStart = true;
        while (true)
        {
            if (atLineStart && BracketDepth == 0)
            {
                atLineStart = false;
                if (!HandleLineStart())
                {
                    break;
                }
                continue;
            }
            atLineStart = false;
            bool hadSpace = SkipSpaces();
            if (Pos >= Source.Length)
            {
                break;
            }
            char c = Source[Pos];
            if (c == '#')
            {
                SkipToLineEnd();
                continue;
            }
            if (c == '\n')
            {
                if (BracketDepth == 0)
                {
                    AddSimple(TokenType.Newline, "\n", hadSpace);
                }
                Pos++;
                Line++;
                LineStart = Pos;
                atLineStart = true;
                continue;
            }
            int before = Tokens.Count;
            LexOne(hadSpace);
            if (Tokens.Count > before)
            {
                Token last = Tokens[^1];
                last.EndLine = Line;
                last.EndCol = Pos - LineStart + 1;
            }
        }
        if (BracketDepth > 0)
        {
            throw new FlyPatchException("unclosed bracket at end of script", Line, 0);
        }
        if (Tokens.Count > 0 && Tokens[^1].Type != TokenType.Newline)
        {
            AddSimple(TokenType.Newline, "\n", true);
        }
        while (IndentStack.Count > 1)
        {
            IndentStack.RemoveAt(IndentStack.Count - 1);
            AddSimple(TokenType.Dedent, "", true);
        }
        AddSimple(TokenType.EOF, "", true);
        return Tokens;
    }

    /// <summary>Processes indentation at the start of a logical line. Returns false at end of input.</summary>
    public bool HandleLineStart()
    {
        while (true)
        {
            int start = Pos;
            while (Pos < Source.Length && (Source[Pos] == ' ' || Source[Pos] == '\t'))
            {
                Pos++;
            }
            if (Pos >= Source.Length)
            {
                return false;
            }
            char c = Source[Pos];
            if (c == '#')
            {
                SkipToLineEnd();
                if (Pos >= Source.Length)
                {
                    return false;
                }
            }
            if (Source[Pos] == '\n')
            {
                Pos++;
                Line++;
                LineStart = Pos;
                continue;
            }
            string indent = Source[start..Pos];
            string current = IndentStack[^1];
            if (indent == current)
            {
                return true;
            }
            if (indent.StartsWith(current))
            {
                IndentStack.Add(indent);
                AddSimple(TokenType.Indent, indent, true);
                return true;
            }
            while (IndentStack.Count > 1 && IndentStack[^1] != indent)
            {
                if (!IndentStack[^1].StartsWith(indent))
                {
                    throw new FlyPatchException("inconsistent indentation (don't mix tabs and spaces within a block)", Line, 1);
                }
                IndentStack.RemoveAt(IndentStack.Count - 1);
                AddSimple(TokenType.Dedent, "", true);
            }
            if (IndentStack[^1] != indent)
            {
                throw new FlyPatchException("indentation doesn't match any outer block", Line, 1);
            }
            return true;
        }
    }

    /// <summary>Skips spaces and tabs. Returns true if any were skipped.</summary>
    public bool SkipSpaces()
    {
        int start = Pos;
        while (Pos < Source.Length && (Source[Pos] == ' ' || Source[Pos] == '\t'))
        {
            Pos++;
        }
        return Pos != start || Pos == LineStart;
    }

    /// <summary>Skips to (but not past) the next newline.</summary>
    public void SkipToLineEnd()
    {
        while (Pos < Source.Length && Source[Pos] != '\n')
        {
            Pos++;
        }
    }

    /// <summary>Adds a token at the current position.</summary>
    public Token AddSimple(TokenType type, string text, bool space)
    {
        Token tok = new() { Type = type, Text = text, Line = Line, Col = Pos - LineStart + 1, SpaceBefore = space };
        Tokens.Add(tok);
        return tok;
    }

    /// <summary>Returns true if the previous token is one that a '.member' could follow.</summary>
    public bool PrevAllowsMember()
    {
        if (Tokens.Count == 0)
        {
            return false;
        }
        Token prev = Tokens[^1];
        return prev.Type == TokenType.Ident || prev.Type == TokenType.Dollar || prev.Type == TokenType.At || prev.Type == TokenType.String || prev.IsOp(")") || prev.IsOp("]") || prev.IsOp("}") || prev.IsOp("?");
    }

    /// <summary>Lexes one non-whitespace token.</summary>
    public void LexOne(bool space)
    {
        int col = Pos - LineStart + 1;
        char c = Source[Pos];
        if (char.IsDigit(c) || (c == '.' && Pos + 1 < Source.Length && char.IsDigit(Source[Pos + 1]) && !PrevAllowsMember()))
        {
            LexNumber(space, col);
            return;
        }
        if (char.IsLetter(c) || c == '_')
        {
            int start = Pos;
            while (Pos < Source.Length && (char.IsLetterOrDigit(Source[Pos]) || Source[Pos] == '_'))
            {
                Pos++;
            }
            Tokens.Add(new() { Type = TokenType.Ident, Text = Source[start..Pos], Line = Line, Col = col, SpaceBefore = space });
            return;
        }
        if (c == '$' || c == '@')
        {
            Pos++;
            int start = Pos;
            while (Pos < Source.Length && (char.IsLetterOrDigit(Source[Pos]) || Source[Pos] == '_'))
            {
                Pos++;
            }
            if (start == Pos)
            {
                throw new FlyPatchException($"expected a name after '{c}'", Line, col);
            }
            Tokens.Add(new() { Type = c == '$' ? TokenType.Dollar : TokenType.At, Text = Source[start..Pos], Line = Line, Col = col, SpaceBefore = space });
            return;
        }
        if (c == '"' || c == '\'')
        {
            LexString(space, col);
            return;
        }
        foreach (string op in Operators)
        {
            if (string.CompareOrdinal(Source, Pos, op, 0, op.Length) == 0)
            {
                if (op == "(" || op == "[" || op == "{")
                {
                    BracketDepth++;
                }
                else if (op == ")" || op == "]" || op == "}")
                {
                    BracketDepth--;
                    if (BracketDepth < 0)
                    {
                        throw new FlyPatchException($"unmatched '{op}'", Line, col);
                    }
                }
                Pos += op.Length;
                Tokens.Add(new() { Type = TokenType.Op, Text = op, Line = Line, Col = col, SpaceBefore = space });
                return;
            }
        }
        throw new FlyPatchException($"unexpected character '{c}'", Line, col);
    }

    /// <summary>Lexes an integer or float literal.</summary>
    public void LexNumber(bool space, int col)
    {
        int start = Pos;
        if (Source[Pos] == '0' && Pos + 1 < Source.Length && (Source[Pos + 1] == 'x' || Source[Pos + 1] == 'X'))
        {
            Pos += 2;
            int hexStart = Pos;
            while (Pos < Source.Length && Uri.IsHexDigit(Source[Pos]))
            {
                Pos++;
            }
            if (hexStart == Pos || !long.TryParse(Source[hexStart..Pos], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hex))
            {
                throw new FlyPatchException("invalid hex number", Line, col);
            }
            Tokens.Add(new() { Type = TokenType.Int, Text = Source[start..Pos], IntValue = hex, Line = Line, Col = col, SpaceBefore = space });
            return;
        }
        bool isFloat = false;
        while (Pos < Source.Length && char.IsDigit(Source[Pos]))
        {
            Pos++;
        }
        if (Pos < Source.Length && Source[Pos] == '.' && Pos + 1 < Source.Length && char.IsDigit(Source[Pos + 1]))
        {
            isFloat = true;
            Pos++;
            while (Pos < Source.Length && char.IsDigit(Source[Pos]))
            {
                Pos++;
            }
        }
        if (Pos < Source.Length && (Source[Pos] == 'e' || Source[Pos] == 'E'))
        {
            int save = Pos;
            Pos++;
            if (Pos < Source.Length && (Source[Pos] == '+' || Source[Pos] == '-'))
            {
                Pos++;
            }
            if (Pos < Source.Length && char.IsDigit(Source[Pos]))
            {
                isFloat = true;
                while (Pos < Source.Length && char.IsDigit(Source[Pos]))
                {
                    Pos++;
                }
            }
            else
            {
                Pos = save;
            }
        }
        string text = Source[start..Pos];
        if (isFloat)
        {
            Tokens.Add(new() { Type = TokenType.Float, Text = text, FloatValue = double.Parse(text, CultureInfo.InvariantCulture), Line = Line, Col = col, SpaceBefore = space });
            return;
        }
        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long val))
        {
            if (ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong uval))
            {
                val = unchecked((long)uval);
            }
            else
            {
                throw new FlyPatchException($"number '{text}' is too large", Line, col);
            }
        }
        Tokens.Add(new() { Type = TokenType.Int, Text = text, IntValue = val, Line = Line, Col = col, SpaceBefore = space });
    }

    /// <summary>Lexes a quoted string, including triple-quoted long strings.</summary>
    public void LexString(bool space, int col)
    {
        char quote = Source[Pos];
        int startLine = Line;
        if (Pos + 2 < Source.Length && Source[Pos + 1] == quote && Source[Pos + 2] == quote)
        {
            string delim = new(quote, 3);
            Pos += 3;
            int end = Source.IndexOf(delim, Pos, StringComparison.Ordinal);
            if (end < 0)
            {
                throw new FlyPatchException("unterminated long string", startLine, col);
            }
            string content = Source[Pos..end];
            foreach (char ch in content)
            {
                if (ch == '\n')
                {
                    Line++;
                }
            }
            if (content.StartsWith('\n'))
            {
                content = content[1..];
            }
            Pos = end + 3;
            LineStart = Math.Max(LineStart, Source.LastIndexOf('\n', end) + 1);
            Tokens.Add(new() { Type = TokenType.String, Text = content, Line = startLine, Col = col, SpaceBefore = space });
            return;
        }
        Pos++;
        StringBuilder sb = new();
        while (true)
        {
            if (Pos >= Source.Length || Source[Pos] == '\n')
            {
                throw new FlyPatchException("unterminated string", startLine, col);
            }
            char ch = Source[Pos];
            if (ch == quote)
            {
                Pos++;
                break;
            }
            if (ch == '\\' && Pos + 1 < Source.Length)
            {
                char next = Source[Pos + 1];
                sb.Append(next switch
                {
                    'n' => '\n',
                    't' => '\t',
                    '"' => '"',
                    '\'' => '\'',
                    '\\' => '\\',
                    _ => throw new FlyPatchException($"unknown escape '\\{next}'", Line, Pos - LineStart + 1)
                });
                Pos += 2;
                continue;
            }
            sb.Append(ch);
            Pos++;
        }
        Tokens.Add(new() { Type = TokenType.String, Text = sb.ToString(), Line = startLine, Col = col, SpaceBefore = space });
    }
}
