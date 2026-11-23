namespace FlyPatch.Lang;

/// <summary>A model a script asks for with model(...) written out in plain text (names as literal strings), found without running the script.</summary>
public class ModelUse
{
    /// <summary>The names to look for, in priority order.</summary>
    public List<string> Names = [];

    /// <summary>The folder: argument, or null.</summary>
    public string Folder;

    /// <summary>The from: argument (where to get the model), or null.</summary>
    public string From;

    /// <summary>The node class whose input the call is the value of ('new X { input: model(...) }', 'X { input: ... }' or 'X.input = model(...)'), or null.</summary>
    public string Class;

    /// <summary>The input of <see cref="Class"/>, or null.</summary>
    public string Input;
}

/// <summary>
/// Which models a script asks for, read from its tokens like <see cref="NodeSources"/>, so missing ones can be listed before anything runs.
/// Only calls whose names are literal strings count; has_model() is a check, so it never counts.
/// </summary>
public static class ModelSources
{
    /// <summary>The model(...) calls in a script whose names are written out, in order. Returns nothing for text that doesn't even lex.</summary>
    public static List<ModelUse> Find(string text)
    {
        List<Token> tokens;
        try
        {
            tokens = new Lexer(text ?? "").Lex();
        }
        catch (FlyPatchException)
        {
            return [];
        }
        List<ModelUse> uses = [];
        for (int i = 0; i + 1 < tokens.Count; i++)
        {
            if (!tokens[i].IsIdent("model") || !tokens[i + 1].IsOp("(") || (i > 0 && tokens[i - 1].IsOp(".")))
            {
                continue;
            }
            ModelUse use = ReadCall(tokens, i + 2);
            if (use is null)
            {
                continue;
            }
            FindContext(tokens, i, use);
            uses.Add(use);
        }
        return uses;
    }

    /// <summary>Reads a model(...) call's arguments from just after its '(': a name or a list of names, then named arguments. Null if a name isn't a literal string.</summary>
    public static ModelUse ReadCall(List<Token> tokens, int j)
    {
        ModelUse use = new();
        if (j < tokens.Count && tokens[j].Type == TokenType.String)
        {
            use.Names.Add(tokens[j].Text);
            j++;
        }
        else if (j < tokens.Count && tokens[j].IsOp("["))
        {
            j++;
            while (j < tokens.Count && !tokens[j].IsOp("]"))
            {
                if (tokens[j].Type != TokenType.String)
                {
                    return null;
                }
                use.Names.Add(tokens[j].Text);
                j++;
                if (j < tokens.Count && tokens[j].IsOp(","))
                {
                    j++;
                }
            }
            j++;
        }
        if (use.Names.Count == 0)
        {
            return null;
        }
        while (j + 1 < tokens.Count && tokens[j].IsOp(","))
        {
            j++;
            if (tokens[j].Type != TokenType.Ident || j + 1 >= tokens.Count || !tokens[j + 1].IsOp(":"))
            {
                break;
            }
            string key = tokens[j].Text;
            j += 2;
            if (j < tokens.Count && tokens[j].Type == TokenType.String && j + 1 < tokens.Count && (tokens[j + 1].IsOp(",") || tokens[j + 1].IsOp(")")))
            {
                if (key == "folder")
                {
                    use.Folder = tokens[j].Text;
                }
                else if (key == "from")
                {
                    use.From = tokens[j].Text;
                }
                j++;
                continue;
            }
            // Any other value: skip it, up to the next ',' or ')' outside brackets.
            int depth = 0;
            while (j < tokens.Count && !(depth == 0 && (tokens[j].IsOp(",") || tokens[j].IsOp(")"))))
            {
                if (tokens[j].IsOp("(") || tokens[j].IsOp("[") || tokens[j].IsOp("{"))
                {
                    depth++;
                }
                else if (tokens[j].IsOp(")") || tokens[j].IsOp("]") || tokens[j].IsOp("}"))
                {
                    depth--;
                }
                j++;
            }
        }
        return use;
    }

    /// <summary>Fills in the node class and input a model(...) call (its 'model' token at <paramref name="at"/>) is the value of, when the text shows it.</summary>
    public static void FindContext(List<Token> tokens, int at, ModelUse use)
    {
        if (at < 2)
        {
            return;
        }
        Token before = tokens[at - 1];
        Token input = tokens[at - 2];
        if (before.IsOp(":") && (input.Type == TokenType.Ident || input.Type == TokenType.String))
        {
            // 'X { input: model(...) }': find the '{' this field is in, then the class before it.
            int depth = 0;
            for (int k = at - 3; k >= 0; k--)
            {
                Token token = tokens[k];
                if (token.IsOp(")") || token.IsOp("]") || token.IsOp("}"))
                {
                    depth++;
                }
                else if (token.IsOp("(") || token.IsOp("["))
                {
                    depth--;
                }
                else if (token.IsOp("{"))
                {
                    if (depth > 0)
                    {
                        depth--;
                        continue;
                    }
                    if (k > 0 && (tokens[k - 1].Type == TokenType.Ident || tokens[k - 1].Type == TokenType.String))
                    {
                        use.Class = tokens[k - 1].Text;
                        use.Input = input.Text;
                    }
                    return;
                }
                if (depth < 0)
                {
                    return;
                }
            }
            return;
        }
        if (before.IsOp("=") && input.Type == TokenType.Ident && at >= 4 && tokens[at - 3].IsOp("."))
        {
            // 'X.input = model(...)' or 'X[first].input = model(...)'.
            int k = at - 4;
            if (tokens[k].IsOp("]"))
            {
                int depth = 0;
                for (; k >= 0; k--)
                {
                    if (tokens[k].IsOp("]"))
                    {
                        depth++;
                    }
                    else if (tokens[k].IsOp("["))
                    {
                        depth--;
                        if (depth == 0)
                        {
                            break;
                        }
                    }
                }
                k--;
            }
            if (k >= 0 && (tokens[k].Type == TokenType.Ident || tokens[k].Type == TokenType.String))
            {
                use.Class = tokens[k].Text;
                use.Input = input.Text;
            }
        }
    }
}
