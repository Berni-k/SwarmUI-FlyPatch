using System.Text.RegularExpressions;
using FlyPatch.Lang;
using FreneticUtilities.FreneticExtensions;
using SwarmUI.Accounts;
using SwarmUI.Builtin_ComfyUIBackend;
using SwarmUI.Core;
using SwarmUI.Text2Image;

namespace FlyPatch.Runtime;

/// <summary>The 'require model_class' check: whether a model is of one of the classes a script is for.</summary>
public static class ModelClassCheck
{
    /// <summary>Whether a model's family (compat class, eg "minimax-h3") or exact architecture (eg "minimax-h3/lora") is the wanted one. Ignores case; '*' matches anything.</summary>
    public static bool Matches(string wanted, T2IModel model)
    {
        string want = wanted.Trim().ToLowerFast();
        bool matches(string id)
        {
            if (id is null)
            {
                return false;
            }
            id = id.ToLowerFast();
            return want.Contains('*') ? Regex.IsMatch(id, "^" + Regex.Escape(want).Replace("\\*", ".*") + "$", RegexOptions.None, TimeSpan.FromSeconds(1)) : id == want;
        }
        return matches(model?.ModelClass?.CompatClass?.ID) || matches(model?.ModelClass?.ID);
    }

    /// <summary>Null when the model is of one of the wanted classes (or there's nothing to check, or the model's class isn't known); otherwise what's wrong, for an error or a warning.</summary>
    public static string Mismatch(List<string> wanted, T2IModel model)
    {
        if (wanted is null || wanted.Count == 0 || model?.ModelClass is null || wanted.Any(w => Matches(w, model)))
        {
            return null;
        }
        string family = model.ModelClass.CompatClass?.ID ?? model.ModelClass.ID;
        return $"this script is for {string.Join(" or ", wanted.Select(w => $"'{w}'"))} models, but the selected model '{model.Name}' is {model.ModelClass.Name} ('{family}')";
    }
}

/// <summary>Turns loose model names into the exact model list entries that Comfy expects.</summary>
public static class ModelResolver
{
    /// <summary>Comfy model folder names that map onto Swarm's own model registries.</summary>
    public static readonly Dictionary<string, string> FolderToSwarmSet = new()
    {
        ["checkpoints"] = "Stable-Diffusion",
        ["diffusion_models"] = "Stable-Diffusion",
        ["unet"] = "Stable-Diffusion",
        ["loras"] = "LoRA",
        ["vae"] = "VAE",
        ["embeddings"] = "Embedding",
        ["controlnet"] = "ControlNet",
        ["clip"] = "Clip",
        ["text_encoders"] = "Clip",
        ["clip_vision"] = "ClipVision"
    };

    /// <summary>Normalizes a model path for comparison: forward slashes, lowercase.</summary>
    public static string Norm(string path)
    {
        return path.Replace('\\', '/').ToLowerFast();
    }

    /// <summary>File name part of a normalized path.</summary>
    public static string BaseName(string normPath)
    {
        int slash = normPath.LastIndexOf('/');
        return slash < 0 ? normPath : normPath[(slash + 1)..];
    }

    /// <summary>Removes a file extension, if any.</summary>
    public static string StripExt(string path)
    {
        int dot = path.LastIndexOf('.');
        int slash = path.LastIndexOf('/');
        return dot > slash + 1 ? path[..dot] : path;
    }

    /// <summary>A model folder name a script may list: plain relative names only (no '..', drive letters or leading '/'), eg 'loras' or 'upscale_models/extra'.</summary>
    public static readonly Regex FolderNameMatcher = new(@"^[A-Za-z0-9_\- ]+(/[A-Za-z0-9_\- ]+)*$", RegexOptions.Compiled);

    /// <summary>
    /// The given names (a node input's dropdown choices, or a model folder's files) without the models the user's role doesn't allow (its model
    /// whitelist and blacklist), like Swarm's own model lists. Only models Swarm lists can be restricted, so other choices (eg sampler names) and
    /// files (eg upscale models) always stay. With no session, or no restrictions, that's all of them.
    /// </summary>
    public static List<string> AllowedFor(Session session, List<string> names)
    {
        if (names is null || session is null || session.User.IsAllowedAllModels)
        {
            return names;
        }
        bool allowed(string name)
        {
            name = name.Replace('\\', '/');
            return session.User.IsAllowedModel(name) || !Program.T2IModelSets.Values.Any(set => set.Models.ContainsKey(name));
        }
        return [.. names.Where(allowed)];
    }

    /// <summary>
    /// Lists the models in a Comfy model folder that the user may use, with the given folder separator. The folder may go on into a subfolder ('loras/Civit/H3'):
    /// then only the models in there (and deeper) are listed, still as their paths from the model folder (what ComfyUI expects).
    /// </summary>
    /// <param name="folder">Comfy folder name, eg 'loras' or 'upscale_models', optionally with a subfolder.</param>
    /// <param name="separator">The separator the backend expects.</param>
    /// <param name="session">The user's session (see <see cref="AllowedFor"/>), or null for all models.</param>
    public static List<string> ListFolder(string folder, string separator, Session session)
    {
        folder = folder.Replace('\\', '/').Trim().TrimEnd('/');
        if (!FolderNameMatcher.IsMatch(folder))
        {
            throw new FlyPatchException($"model folder '{folder}' must be a plain folder name inside the model folders (eg \"loras\", \"upscale_models\" or \"loras/some subfolder\")");
        }
        string root = folder.Before('/');
        string sub = folder.Contains('/') ? Norm(folder.After('/')) + "/" : null;
        IEnumerable<string> names;
        if (FolderToSwarmSet.TryGetValue(root.ToLowerFast(), out string setName) && Program.T2IModelSets.TryGetValue(setName, out T2IModelHandler handler))
        {
            names = handler.Models.Keys;
        }
        else
        {
            names = ComfyUIBackendExtension.InternalListModelsFor(root, false).Select(n => n.Replace('\\', '/'));
        }
        if (sub is not null)
        {
            names = names.Where(n => Norm(n).StartsWith(sub));
        }
        return AllowedFor(session, [.. names.Select(n => n.Replace("/", separator)).Distinct().Order()]);
    }

    /// <summary>Converts a simple glob ('*' any characters, '?' one character) into a case-insensitive regex for a whole path, or for its end starting at a folder boundary.</summary>
    public static Regex GlobToRegex(string glob)
    {
        string pattern = "^(?:.*/)?" + Regex.Escape(glob).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    /// <summary>Finds the candidates matching the query, using the first matching tier.</summary>
    public static List<string> Match(string query, List<string> candidates)
    {
        string q = Norm(query.Trim());
        string qBase = BaseName(q);
        List<(string Original, string Norm)> items = [.. candidates.Select(c => (c, Norm(c)))];
        bool hasFolder = q.Contains('/');
        List<Func<string, bool>> tiers =
        [
            n => n == q,
            n => StripExt(n) == q,
            // A name with folders ('speedup/model') must sit in such a folder; a plain name matches in any folder.
            hasFolder ? (n => n.EndsWith("/" + q) || StripExt(n).EndsWith("/" + q)) : (n => BaseName(n) == qBase || StripExt(BaseName(n)) == qBase)
        ];
        if (q.Contains('*') || q.Contains('?'))
        {
            // Matches the whole path, or its end from any folder: 'pi_h3*' and 'speedup/pi_h3*' also find 'Civit/speedup/pi_h3_x.safetensors'.
            Regex glob = GlobToRegex(q);
            tiers.Add(n => glob.IsMatch(n));
        }
        else
        {
            // A name with folders only matches within its folders (path contains); a plain name also by part of the file name.
            if (!hasFolder)
            {
                tiers.Add(n => BaseName(n).Contains(qBase));
            }
            tiers.Add(n => n.Contains(q));
        }
        foreach (Func<string, bool> tier in tiers)
        {
            List<string> matches = [.. items.Where(i => tier(i.Norm)).Select(i => i.Original).Distinct()];
            if (matches.Count > 0)
            {
                return matches;
            }
        }
        return [];
    }

    /// <summary>Resolves a model query against the candidates. Returns the match, or throws a descriptive error.</summary>
    /// <param name="query">The user's model name, path, or glob.</param>
    /// <param name="candidates">The allowed values.</param>
    /// <param name="any">If true, pick the best of several matches rather than failing.</param>
    /// <param name="where">Description of where the candidates came from, for errors.</param>
    public static string Resolve(string query, List<string> candidates, bool any, string where)
    {
        List<string> matches = Match(query, candidates);
        if (matches.Count == 1)
        {
            return matches[0];
        }
        if (matches.Count > 1)
        {
            List<string> sorted = [.. matches.OrderBy(m => m.Length).ThenBy(m => m, StringComparer.OrdinalIgnoreCase)];
            if (any)
            {
                SwarmUI.Utils.Logs.Debug($"FlyPatch: model(\"{query}\") matched {matches.Count} models in {where}, picked '{sorted[0]}'");
                return sorted[0];
            }
            string list = string.Join(", ", sorted.Take(10).Select(m => $"'{m}'"));
            string more = sorted.Count > 10 ? $" (and {sorted.Count - 10} more)" : "";
            throw new FlyPatchException($"model(\"{query}\") is ambiguous in {where}: {list}{more}. Be more specific, or pass any: true");
        }
        if (candidates.Count == 0)
        {
            throw new FlyPatchException($"model(\"{query}\"): no models found in {where}");
        }
        Dictionary<string, string> stems = [];
        foreach (string candidate in candidates)
        {
            stems.TryAdd(StripExt(BaseName(Norm(candidate))), candidate);
        }
        List<string> close = [.. Fuzzy.Closest(StripExt(BaseName(Norm(query))), stems.Keys, 5).Select(s => stems[s])];
        throw new FlyPatchException($"model(\"{query}\"): no match in {where}{Fuzzy.DidYouMean(close)}");
    }

    /// <summary>How a model() call names its queries in messages: model("a") or model(["a", "b"]).</summary>
    public static string Describe(List<string> queries)
    {
        return queries.Count == 1 ? $"model(\"{queries[0]}\")" : $"model([{string.Join(", ", queries.Select(q => $"\"{q}\""))}])";
    }

    /// <summary>
    /// Resolves a priority list of model queries (eg the full name first and a glob last): the first query with any match wins, and a query
    /// matching several models picks the shortest path, since the list already says any of them will do. A single query works like <see cref="Resolve"/>.
    /// </summary>
    public static string ResolveFirst(List<string> queries, List<string> candidates, bool any, string where)
    {
        if (queries.Count == 1)
        {
            return Resolve(queries[0], candidates, any, where);
        }
        foreach (string query in queries)
        {
            List<string> matches = Match(query, candidates);
            if (matches.Count > 0)
            {
                string best = matches.OrderBy(m => m.Length).ThenBy(m => m, StringComparer.OrdinalIgnoreCase).First();
                if (matches.Count > 1)
                {
                    SwarmUI.Utils.Logs.Debug($"FlyPatch: model(\"{query}\") matched {matches.Count} models in {where}, picked '{best}'");
                }
                return best;
            }
        }
        if (candidates.Count == 0)
        {
            throw new FlyPatchException($"{Describe(queries)}: no models found in {where}");
        }
        Dictionary<string, string> stems = [];
        foreach (string candidate in candidates)
        {
            stems.TryAdd(StripExt(BaseName(Norm(candidate))), candidate);
        }
        List<string> close = [.. Fuzzy.Closest(StripExt(BaseName(Norm(queries[0]))), stems.Keys, 5).Select(s => stems[s])];
        throw new FlyPatchException($"{Describe(queries)}: none of these names match in {where}{Fuzzy.DidYouMean(close)}");
    }

    /// <summary>Whether any of the queries matches one of the candidates (for checking a model is there without picking one).</summary>
    public static bool AnyMatch(List<string> queries, List<string> candidates)
    {
        return queries.Any(q => Match(q, candidates).Count > 0);
    }
}
