using SwarmUI.Core;

namespace FlyPatch;

/// <summary>
/// The ComfyUI node packs FlyPatch vouches for. A script that names one ('require node ... from') gets an Install button, which is Swarm's own
/// installer. For any other repository, FlyPatch only links to it. To trust another pack, look through its code, then add a line here.
/// </summary>
public static class TrustedNodePacks
{
    /// <summary>The packs: display name, ID, repository URL (https, without a trailing '/' or '.git') and author.</summary>
    public static readonly List<InstallableFeatures.ComfyInstallableFeature> Packs =
    [
        new("pi-Flow", "flypatch_piflow", "https://github.com/Lakonik/ComfyUI-piFlow", "Lakonik"),
        new("MiniMax H3 Latent Upscaler", "flypatch_h3_latent_upscaler", "https://github.com/LBH-123-AI/Comfyui_Minimax_h3_latent_Upscaler", "LBH-123-AI"),
        new("MiniMax H3 RefMods", "flypatch_h3_refmods", "https://github.com/Luisacaotica/ComfyUI-MiniMaxH3Mod", "Luisacaotica"),
        new("NVIDIA RTX Video", "flypatch_nvidia_vfx", "https://github.com/Comfy-Org/ComfyUI_Nvidia_VFX_Nodes", "Comfy-Org")
    ];

    /// <summary>Adds the packs to Swarm's installable features, except ones that core or another extension already registered.</summary>
    public static void Register()
    {
        foreach (InstallableFeatures.ComfyInstallableFeature pack in Packs)
        {
            if (!InstallableFeatures.ComfyFeatures.Values.Any(f => f.URL.Equals(pack.URL, StringComparison.OrdinalIgnoreCase)))
            {
                InstallableFeatures.RegisterInstallableFeature(pack);
            }
        }
    }
}
