using System.Text.RegularExpressions;
using FlyPatch.Lang;
using FreneticUtilities.FreneticExtensions;
using SwarmUI.Builtin_ComfyUIBackend;
using SwarmUI.Core;
using SwarmUI.Text2Image;

namespace FlyPatch.Runtime;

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

    /// <summary>Lists the models in a Comfy model folder, with the given folder separator.</summary>
    /// <param name="folder">Comfy folder name, eg 'loras' or 'upscale_models'.</param>
    /// <param name="separator">The separator the backend expects.</param>
    public static List<string> ListFolder(string folder, string separator)
    {
        folder = folder.Replace('\\', '/').Trim();
        if (!FolderNameMatcher.IsMatch(folder))
        {
            throw new FlyPatchException($"model folder '{folder}' must be a plain folder name inside the model folders (eg \"loras\" or \"upscale_models\")");
        }
        IEnumerable<string> names;
        if (FolderToSwarmSet.TryGetValue(folder.ToLowerFast(), out string setName) && Program.T2IModelSets.TryGetValue(setName, out T2IModelHandler handler))
        {
            names = handler.Models.Keys;
        }
        else
        {
            names = ComfyUIBackendExtension.InternalListModelsFor(folder, false).Select(n => n.Replace('\\', '/'));
        }
        return [.. names.Select(n => n.Replace("/", separator)).Distinct().Order()];
    }

    /// <summary>Converts a simple glob ('*', '?') into a case-insensitive regex.</summary>
    public static Regex GlobToRegex(string glob)
    {
        string pattern = "^" + Regex.Escape(glob).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    /// <summary>Finds the candidates matching the query, using the first matching tier.</summary>
    public static List<string> Match(string query, List<string> candidates)
    {
        string q = Norm(query.Trim());
        string qBase = BaseName(q);
        List<(string Original, string Norm)> items = [.. candidates.Select(c => (c, Norm(c)))];
        List<Func<string, bool>> tiers =
        [
            n => n == q,
            n => StripExt(n) == q,
            n => BaseName(n) == qBase || StripExt(BaseName(n)) == qBase
        ];
        if (q.Contains('*') || q.Contains('?'))
        {
            Regex glob = GlobToRegex(q);
            tiers.Add(n => glob.IsMatch(n));
        }
        else
        {
            tiers.Add(n => BaseName(n).Contains(qBase));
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
}
