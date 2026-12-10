using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Arcade.UI.SongSelect;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Rhythm;
using UnityEngine;

namespace CustomsCache;

/// <summary>
/// The arcade song select rebuilds its whole song database every time its scene
/// loads (entering arcade, and Back from every score screen): it decodes every
/// custom cover.png at full size, parses every chart, and scans the high-score list
/// once per chart, all in one frame. This plugin keeps that work between loads:
///
/// - Custom songs are cached per CustomSongs folder and rebuilt only when the
///   folder's files change (name, size or write time of any top-level file), so
///   charts installed, replaced or deleted while the game runs still show up.
/// - Covers are loaded exactly as the game loads them, once, and kept. Optionally
///   (CoverSize) they're shrunk and cached on disk instead.
/// - Chart headers are parsed once per distinct file content.
/// - High scores are indexed once per rebuild instead of scanned once per chart.
/// </summary>
[BepInPlugin(Guid, "Customs Cache", Version)]
public sealed class Plugin : BaseUnityPlugin
{
    public const string Guid = "seridescent.unbeatable.customscache";
    public const string Version = "0.2.0";

    internal static ManualLogSource Log;
    internal static int CoverSize;
    internal static string CoverCacheDir;

    private void Awake()
    {
        Log = Logger;
        CoverSize = Config.Bind("Covers", "CoverSize", 0,
            "0 loads covers exactly as the game does (full size). Above 0, covers larger than this many " +
            "pixels on their longest side are shrunk to it, without mipmaps, and cached as small PNGs in " +
            "BepInEx/cache/CustomsCache: less memory, and a faster first song list visit from the second " +
            "session on, at some loss of sharpness.").Value;
        CoverCacheDir = Path.Combine(Paths.CachePath, "CustomsCache", "covers");
        new Harmony(Guid).PatchAll(typeof(Plugin).Assembly);
        Log.LogInfo(CoverSize > 0 ? $"loaded; shrinking covers to {CoverSize} px" : "loaded; covers at full size");
    }
}

/// <summary>Times every rebuild, and marks it so the other patches only act inside it.</summary>
[HarmonyPatch(typeof(ArcadeSongDatabase), nameof(ArcadeSongDatabase.LoadDatabase))]
internal static class LoadDatabasePatch
{
    internal static bool Active;

    private static void Prefix(out Stopwatch __state)
    {
        __state = Stopwatch.StartNew();
        Active = true;
        ScoresPatch.BuildIndex();
    }

    private static void Finalizer(Stopwatch __state, ArcadeSongDatabase __instance)
    {
        Active = false;
        ScoresPatch.Index = null;
        Plugin.Log.LogInfo($"song database rebuilt in {__state.ElapsedMilliseconds} ms " +
                           $"({__instance.SongDatabase?.Count ?? 0} charts)");
    }
}

/// <summary>Replaces LoadCustoms with a per-folder cache.</summary>
[HarmonyPatch(typeof(ArcadeSongDatabase), "LoadCustoms")]
internal static class LoadCustomsPatch
{
    private sealed class Entry
    {
        public string Fingerprint;
        public BeatmapIndex.Song Song;
    }

    private static readonly Dictionary<string, Entry> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly BeatmapIndex.Category CustomCategory =
        (BeatmapIndex.Category)AccessTools.Field(typeof(ArcadeSongDatabase), "customCategory").GetValue(null);

    private static bool Prefix(BeatmapParserEngine.SectionTypes ____beatmapSectionsToRead,
        ref List<BeatmapIndex.Song> __result)
    {
        var sw = Stopwatch.StartNew();
        var root = Path.Combine(Application.persistentDataPath, "CustomSongs");
        var songs = new List<BeatmapIndex.Song>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int reused = 0, built = 0;
        Covers.Ms = 0;
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            seen.Add(folder);
            try
            {
                if (Refresh(folder, ____beatmapSectionsToRead, out var song)) built++;
                else reused++;
                if (song != null) songs.Add(song);
            }
            catch (Exception e)
            {
                // A folder being swapped in or deleted right now. The game would throw
                // out of the whole rebuild; skip just this one and retry next time.
                Cache.Remove(folder);
                Plugin.Log.LogWarning($"skipped {Path.GetFileName(folder)}: {e.Message}");
            }
        }
        foreach (var gone in Cache.Keys.Where(k => !seen.Contains(k)).ToList())
            Cache.Remove(gone);
        Plugin.Log.LogInfo($"custom songs: {reused} cached, {built} loaded, {sw.ElapsedMilliseconds} ms ({Covers.Ms:F0} ms covers)");
        __result = songs;
        return false;
    }

    /// <summary>The folder's song, rebuilt if its files changed. True if it was rebuilt.</summary>
    internal static bool Refresh(string folder, BeatmapParserEngine.SectionTypes sections, out BeatmapIndex.Song song)
    {
        var fingerprint = Fingerprint(folder);
        if (Cache.TryGetValue(folder, out var entry) && entry.Fingerprint == fingerprint)
        {
            song = entry.Song;
            return false;
        }
        song = Build(folder, sections);
        Cache[folder] = new Entry { Fingerprint = fingerprint, Song = song };
        return true;
    }

    /// <summary>Every top-level file's name, size and write time.</summary>
    private static string Fingerprint(string folder)
    {
        var sb = new StringBuilder();
        foreach (var f in new DirectoryInfo(folder).GetFiles().OrderBy(f => f.Name, StringComparer.Ordinal))
            sb.Append(f.Name).Append('|').Append(f.Length).Append('|').Append(f.LastWriteTimeUtc.Ticks).Append('\n');
        return sb.ToString();
    }

    /// <summary>The game's LoadCustoms, for one folder.</summary>
    private static BeatmapIndex.Song Build(string folder, BeatmapParserEngine.SectionTypes sections)
    {
        var cover = Covers.Load(Path.Combine(folder, "cover.png"));
        string video = null;
        if (File.Exists(Path.Combine(folder, "video.mp4"))) video = Path.Combine(folder, "video.mp4");
        if (File.Exists(Path.Combine(folder, "video.webm"))) video = Path.Combine(folder, "video.webm");

        BeatmapIndex.Song song = null;
        foreach (var file in Directory.EnumerateFiles(folder, "*.txt", SearchOption.TopDirectoryOnly))
        {
            var beatmap = BeatmapParser.ParseBeatmap(File.ReadAllText(file), sections);
            song ??= BeatmapIndex.Song.CreateCustomSong(beatmap, CustomCategory, folder, cover, video);
            try
            {
                song.AddBeatmapToCustomSong(beatmap, file, Path.GetFileName(file));
            }
            catch (Exception)
            {
                // Same as the game: bad difficulty name or a duplicate slot.
            }
        }
        return song;
    }
}

internal static class Covers
{
    /// <summary>Milliseconds spent loading covers in the current LoadCustoms, for the log.</summary>
    internal static double Ms;

    /// <summary>A sprite for cover.png; null when there's no cover.</summary>
    public static Sprite Load(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        var sw = Stopwatch.StartNew();
        var sprite = Plugin.CoverSize > 0 ? LoadShrunk(info, Plugin.CoverSize) : LoadAsGame(path);
        sprite.texture.hideFlags = HideFlags.DontUnloadUnusedAsset;
        sprite.hideFlags = HideFlags.DontUnloadUnusedAsset;
        Ms += sw.Elapsed.TotalMilliseconds;
        return sprite;
    }

    /// <summary>The game's own cover loading: full size, readable, mip chain, default sprite.</summary>
    private static Sprite LoadAsGame(string path)
    {
        var tex = new Texture2D(2, 2);
        tex.LoadImage(File.ReadAllBytes(path));
        return Sprite.Create(tex, new Rect(0f, 0f, tex.width, tex.height), Vector2.zero);
    }

    /// <summary>
    /// Opt-in: shrink covers whose longest side is over <paramref name="size"/> and keep
    /// the small PNG in BepInEx/cache so later sessions skip the full-size decode. The
    /// texture has no mip chain and no CPU copy, and the sprite is a plain quad, which
    /// is all a UI Image draws anyway.
    /// </summary>
    private static Sprite LoadShrunk(FileInfo info, int size)
    {
        var key = Hash($"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{size}");
        var cached = Path.Combine(Plugin.CoverCacheDir, key + ".png");
        Texture2D tex = null;
        if (File.Exists(cached))
        {
            tex = NewTexture();
            if (!tex.LoadImage(File.ReadAllBytes(cached), markNonReadable: true))
            {
                UnityEngine.Object.Destroy(tex);
                tex = null;
            }
        }
        if (tex == null)
        {
            tex = NewTexture();
            tex.LoadImage(File.ReadAllBytes(info.FullName), markNonReadable: true);
            if (Math.Max(tex.width, tex.height) > size)
            {
                var small = Shrink(tex, size);
                UnityEngine.Object.Destroy(tex);
                tex = small;
                TryWrite(cached, tex);
                tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            }
        }
        return Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), Vector2.zero, 100f, 0, SpriteMeshType.FullRect);
    }

    private static Texture2D NewTexture() => new(2, 2, TextureFormat.RGBA32, false);

    /// <summary>GPU bilinear downscale, halving in steps so large covers don't alias.</summary>
    private static Texture2D Shrink(Texture2D src, int size)
    {
        var scale = (float)size / Math.Max(src.width, src.height);
        int w = Math.Max(1, Mathf.RoundToInt(src.width * scale)), h = Math.Max(1, Mathf.RoundToInt(src.height * scale));
        var prev = RenderTexture.active;
        Texture current = src;
        RenderTexture tmp = null;
        int cw = src.width, ch = src.height;
        while (cw / 2 >= w && ch / 2 >= h)
        {
            cw /= 2; ch /= 2;
            var next = RenderTexture.GetTemporary(cw, ch, 0, RenderTextureFormat.ARGB32);
            Graphics.Blit(current, next);
            if (tmp != null) RenderTexture.ReleaseTemporary(tmp);
            current = tmp = next;
        }
        var final = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32);
        Graphics.Blit(current, final);
        if (tmp != null) RenderTexture.ReleaseTemporary(tmp);
        RenderTexture.active = final;
        var dst = NewTexture();
        dst.Reinitialize(w, h);
        dst.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
        dst.Apply(false, false);
        RenderTexture.active = prev;
        RenderTexture.ReleaseTemporary(final);
        return dst;
    }

    private static void TryWrite(string path, Texture2D tex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, tex.EncodeToPNG());
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning($"cover cache write failed: {e.Message}");
        }
    }

    private static string Hash(string s)
    {
        using var sha = System.Security.Cryptography.SHA1.Create();
        return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(s)).Take(12).Select(b => b.ToString("x2")));
    }
}

/// <summary>
/// Inside a rebuild, parse each distinct chart text once per session. The song list
/// only reads the parsed charts (metadata and timing points for display and the
/// preview's beat), never changes them.
/// </summary>
[HarmonyPatch(typeof(BeatmapParserEngine), nameof(BeatmapParserEngine.ReadBeatmap))]
internal static class ReadBeatmapPatch
{
    private static readonly Dictionary<(ulong, int, BeatmapParserEngine.SectionTypes), Beatmap> Cache = new();

    private static bool Prefix(string contents, ref Beatmap beatmap, BeatmapParserEngine.SectionTypes loadedSections,
        out (ulong, int, BeatmapParserEngine.SectionTypes)? __state)
    {
        __state = null;
        if (!LoadDatabasePatch.Active || contents == null) return true;
        var key = (Fnv1a(contents), contents.Length, loadedSections);
        if (Cache.TryGetValue(key, out var cached) && cached)
        {
            if (beatmap && beatmap != cached) UnityEngine.Object.Destroy(beatmap);
            beatmap = cached;
            return false;
        }
        __state = key;
        return true;
    }

    private static void Postfix(ref Beatmap beatmap, (ulong, int, BeatmapParserEngine.SectionTypes)? __state)
    {
        if (__state is not { } key || !beatmap) return;
        beatmap.hideFlags = HideFlags.DontUnloadUnusedAsset;
        Cache[key] = beatmap;
    }

    private static ulong Fnv1a(string s)
    {
        var h = 14695981039346656037UL;
        foreach (var c in s) { h ^= c; h *= 1099511628211UL; }
        return h;
    }
}

/// <summary>Inside a rebuild, answer GetAllScores from an index built once.</summary>
[HarmonyPatch(typeof(HighScoreList), nameof(HighScoreList.GetAllScores))]
internal static class ScoresPatch
{
    internal static Dictionary<string, List<KeyValuePair<string, HighScoreItem>>> Index;

    internal static void BuildIndex()
    {
        Index = null;
        var all = FileStorage.highscores?._highScores;
        if (all == null) return;
        var index = new Dictionary<string, List<KeyValuePair<string, HighScoreItem>>>();
        foreach (var kv in all)
        {
            // GetAllScores(song) matches keys starting with song + "\" and keys the
            // result by the text from the key's last backslash on.
            var tail = kv.Key.Substring(kv.Key.LastIndexOf('\\') is var l and >= 0 ? l : kv.Key.Length);
            for (var i = kv.Key.IndexOf('\\'); i >= 0; i = kv.Key.IndexOf('\\', i + 1))
            {
                var prefix = kv.Key.Substring(0, i);
                if (!index.TryGetValue(prefix, out var list)) index[prefix] = list = new();
                list.Add(new KeyValuePair<string, HighScoreItem>(tail, kv.Value));
            }
        }
        Index = index;
    }

    private static bool Prefix(HighScoreList __instance, string song, ref Dictionary<string, HighScoreItem> __result)
    {
        if (!LoadDatabasePatch.Active || Index == null || __instance._highScores != FileStorage.highscores?._highScores)
            return true;
        var result = new Dictionary<string, HighScoreItem>();
        if (Index.TryGetValue(song, out var list))
            foreach (var kv in list)
                result[kv.Key] = kv.Value; // ToDictionary would throw on a duplicate; last wins is gentler.
        __result = result;
        return false;
    }
}
