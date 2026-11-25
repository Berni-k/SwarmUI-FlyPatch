using System.Text.RegularExpressions;

namespace FlyPatch.Lang;

/// <summary>
/// Which node classes a script uses, and where they come from ('require node "X" from "https://github.com/owner/repo"'),
/// read from the script's tokens, so it works without running (or even fully parsing) the script.
/// </summary>
public static class NodeSources
{
    /// <summary>
    /// A node pack repository URL FlyPatch accepts: https, a host, then exactly an owner and a repository name.
    /// Strict on purpose: it's shown as a link to clone from, and compared with the URLs of the packs Swarm can install (see <see cref="TrustedNodePacks"/>).
    /// </summary>
    public static readonly Regex RepoUrlMatcher = new(@"^https://[A-Za-z0-9][A-Za-z0-9.-]*(/[A-Za-z0-9_][A-Za-z0-9_.-]*){2}$", RegexOptions.Compiled);

    /// <summary>Cleans a node pack repository URL (trims it, drops a trailing '/' or '.git'), or returns null if it isn't an https://host/owner/repo URL.</summary>
    public static string CleanRepoUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }
        url = url.Trim().TrimEnd('/');
        if (url.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            url = url[..^4];
        }
        return RepoUrlMatcher.IsMatch(url) ? url : null;
    }

    /// <summary>
    /// The node classes a script creates ('new X') or requires ('require node "X"'), in order of first use, each with the repository a
    /// 'require node ... from' line names for it (or null). Returns nothing for text that doesn't even lex.
    /// </summary>
    public static List<(string Node, string Source)> Find(string text)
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
        List<string> order = [];
        Dictionary<string, string> sources = [];
        void use(string node, string source)
        {
            if (!sources.ContainsKey(node))
            {
                order.Add(node);
                sources[node] = null;
            }
            sources[node] ??= source;
        }
        for (int i = 0; i < tokens.Count - 1; i++)
        {
            Token token = tokens[i];
            Token next = tokens[i + 1];
            if (token.IsIdent("new") && (next.Type == TokenType.Ident || next.Type == TokenType.String))
            {
                use(next.Text, null);
            }
            else if (token.IsIdent("require") && next.IsIdent("node"))
            {
                List<string> nodes = [];
                int j = i + 2;
                while (j < tokens.Count && tokens[j].Type == TokenType.String)
                {
                    nodes.Add(tokens[j].Text);
                    j++;
                    if (j < tokens.Count && tokens[j].IsOp(","))
                    {
                        j++;
                    }
                }
                string source = j + 1 < tokens.Count && tokens[j].IsIdent("from") && tokens[j + 1].Type == TokenType.String ? CleanRepoUrl(tokens[j + 1].Text) : null;
                foreach (string node in nodes)
                {
                    use(node, source);
                }
            }
        }
        return [.. order.Select(n => (n, sources[n]))];
    }

    /// <summary>The model classes a script's 'require model_class "a", "b"' lines name (any one will do), read from its tokens. Empty when there are none, or for text that doesn't even lex.</summary>
    public static List<string> FindModelClasses(string text)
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
        List<string> classes = [];
        for (int i = 0; i + 2 < tokens.Count; i++)
        {
            if (!tokens[i].IsIdent("require") || !tokens[i + 1].IsIdent("model_class"))
            {
                continue;
            }
            int j = i + 2;
            while (j < tokens.Count && tokens[j].Type == TokenType.String)
            {
                classes.Add(tokens[j].Text.Trim());
                j++;
                if (j < tokens.Count && tokens[j].IsOp(","))
                {
                    j++;
                }
            }
        }
        return classes;
    }
}
