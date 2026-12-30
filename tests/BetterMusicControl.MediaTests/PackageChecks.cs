using System.Runtime.Loader;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using BetterMusicControl.Backend;

internal static class PackageChecks
{
    // Inspect the actual shipped bytes without loading the plugin or starting any media session.
    public static void Verify(string zipPath, Action<bool, string> check, bool smoke)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        byte[] Read(string entry)
        {
            using var stream = (zip.GetEntry(entry) ?? throw new InvalidDataException(entry)).Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }

        using var plugin = new PEReader(new MemoryStream(Read("BetterMusicControl.dll")));
        var metadata = plugin.GetMetadataReader();
        var version = metadata.GetAssemblyDefinition().Version;
        using var manifest = JsonDocument.Parse(Read("BetterMusicControl.json"));
        check(version.ToString() == manifest.RootElement.GetProperty("AssemblyVersion").GetString()
            && version == typeof(MediaBackend).Assembly.GetName().Version, "主程序集、清单、后端版本一致");
        check(!zip.Entries.Any(e => e.Name is "WinRT.Runtime.dll" or "Microsoft.Windows.SDK.NET.dll"
            or "BetterMusicControl.Backend.dll"), "主包不携带额外后端或 WinRT DLL");
        var types = metadata.TypeDefinitions.Select(h => metadata.GetString(metadata.GetTypeDefinition(h).Name)).ToHashSet();
        var assets = metadata.ManifestResources.Select(h => metadata.GetString(metadata.GetManifestResource(h).Name)).ToHashSet();
        foreach (var (skin, count) in new[] { ("Gemini", 2), ("DeepSeek", 2), ("Claude", 2), ("Gpt", 3), ("Jokebear", 5) })
        {
            var prefix = "BetterMusicControl.Embedded." + skin.ToLowerInvariant() + "_";
            check(types.Contains(skin + "Skin") && assets.Count(name => name.StartsWith(prefix, StringComparison.Ordinal)
                && name.EndsWith(".png", StringComparison.Ordinal)) >= count, skin + " 皮肤和嵌入图片齐全");
        }
        check(new[] { 24, 48, 96 }.All(px => assets.Contains($"BetterMusicControl.Embedded.icons_hd_{px}.png")),
            "三档图标图集已嵌入");
        var resource = metadata.ManifestResources.Select(metadata.GetManifestResource).Single(r =>
            metadata.GetString(r.Name) == "BetterMusicControl.Embedded.BetterMusicControl.Backend.dll");
        var directory = plugin.PEHeaders.CorHeader!.ResourcesDirectory;
        var bytes = plugin.GetSectionData(checked(directory.RelativeVirtualAddress + (int)resource.Offset));
        var reader = bytes.GetReader();
        var backend = reader.ReadBytes(reader.ReadInt32());
        check(backend.AsSpan().SequenceEqual(File.ReadAllBytes(typeof(MediaBackend).Assembly.Location)),
            "主 DLL 内嵌后端与本次测试的后端逐字节相同");
        if (!smoke) return;

        // Opt in only on trusted, locally built archives. Do not refresh/control a player.
        var pluginBytes = Read("BetterMusicControl.dll");
        for (int i = 1; i <= 3; ++i)
        {
            var context = new AssemblyLoadContext($"BmcSmoke{i}", isCollectible: true);
            var temp = Directory.CreateTempSubdirectory("bmc-smoke-");
            try
            {
                var assembly = context.LoadFromStream(new MemoryStream(pluginBytes));
                var type = assembly.GetType("BetterMusicControl.BackendClient", true)!;
                using var client = (IDisposable)Activator.CreateInstance(type, temp.FullName, AppContext.BaseDirectory)!;
                type.GetMethod("SetSessionChangedCallback")!.Invoke(client, new object?[] { null });
                check((string?)type.GetMethod("GetLastActionError")!.Invoke(client, null) == "",
                    $"成品主 DLL 初始化客户端并绑定后端接口，第 {i} 次");
            }
            finally
            {
                context.Unload();
                temp.Delete(recursive: true);
            }
        }
    }
}
