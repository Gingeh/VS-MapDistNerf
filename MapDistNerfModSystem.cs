using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ProtoBuf;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace MapDistNerf;

[HarmonyPatch(typeof(ChunkMapLayer), nameof(ChunkMapLayer.GenerateChunkImage))]
public static class ChunkMapLayerDistancePatch
{
    private static readonly ConcurrentDictionary<FastVec2i, byte> UnexploredCache = [];

    private static readonly Action<ChunkMapLayer, FastVec2i, int[]> LoadFromChunkPixels =
        AccessTools.MethodDelegate<Action<ChunkMapLayer, FastVec2i, int[]>>(
            AccessTools.Method(typeof(ChunkMapLayer), "loadFromChunkPixels", [typeof(FastVec2i), typeof(int[])]));

    public static double SquaredMaxDistance { get; set; } = double.MinValue;

    public static void Cleanup()
    {
        SquaredMaxDistance = double.MinValue;
        UnexploredCache.Clear();
    }

    private static bool Prefix(
        ChunkMapLayer __instance,
        FastVec2i chunkPos,
        ref int[] __result,
        ConcurrentDictionary<FastVec2i, MultiChunkMapComponent> ___loadedMapData,
        MapDB ___mapdb,
        ICoreClientAPI ___capi)
    {
        if (IsWithinMapGenRadius(chunkPos, ___capi))
        {
            UnexploredCache.TryRemove(chunkPos, out _);
            return true;
        }

        __result = null!;

        if (IsChunkRendered(___loadedMapData, chunkPos) || UnexploredCache.ContainsKey(chunkPos)) return false;

        try
        {
            var mapPiece = ___mapdb.GetMapPiece(chunkPos);
            if (mapPiece?.Pixels != null)
                LoadFromChunkPixels(__instance, chunkPos, mapPiece.Pixels);
            else
                UnexploredCache.TryAdd(chunkPos.Copy(), 0);
        }
        catch (Exception ex) when (ex is ProtoException or OverflowException)
        {
            UnexploredCache.TryAdd(chunkPos.Copy(), 0);
        }

        return false;
    }

    private static bool IsWithinMapGenRadius(FastVec2i chunkPos, ICoreClientAPI capi)
    {
        var playerPos = capi.World?.Player?.Entity?.Pos;
        if (playerPos == null) return false;
        var distX = chunkPos.X * 32 + 16 - playerPos.X;
        var distZ = chunkPos.Y * 32 + 16 - playerPos.Z;
        var squaredDist = distX * distX + distZ * distZ;
        return squaredDist <= SquaredMaxDistance;
    }

    private static bool IsChunkRendered(
        IDictionary<FastVec2i, MultiChunkMapComponent> loadedMapData,
        FastVec2i chunkPos)
    {
        var dx = chunkPos.X % 3;
        var dz = chunkPos.Y % 3;
        if (dx < 0 || dz < 0) return false;

        var key = new FastVec2i(chunkPos.X / 3, chunkPos.Y / 3);
        return loadedMapData.TryGetValue(key, out var comp)
               && comp.IsChunkSet(dx, dz);
    }
}

/// <summary>
///     Vanilla VS doesn't increment the map save timer, lol.
/// </summary>
[HarmonyPatch(typeof(ChunkMapLayer), nameof(ChunkMapLayer.OnOffThreadTick))]
public static class DiskSaveFixPatch
{
    private static void Prefix(
        float dt,
        ref float ___diskSaveAccum,
        ref float ___genAccum,
        Dictionary<FastVec2i, MapPieceDB> ___toSaveList,
        IWorldMapManager ___mapSink)
    {
        if (___toSaveList.Count == 0) return;
        ___diskSaveAccum += dt;

        if (!___mapSink.IsShuttingDown) return;
        ___genAccum = 1f;
        ___diskSaveAccum = 5f;
    }
}

[HarmonyPatch(typeof(ChunkMapLayer), nameof(ChunkMapLayer.Dispose))]
public static class DisposeSavePatch
{
    private static void Prefix(
        Dictionary<FastVec2i, MapPieceDB> ___toSaveList,
        MapDB? ___mapdb)
    {
        if (___mapdb == null || ___toSaveList.Count == 0) return;

        try
        {
            ___mapdb.SetMapPieces(___toSaveList);
            ___toSaveList.Clear();
        }
        catch (InvalidOperationException)
        {
            // database already closed
        }
    }
}

public class MapDistNerfConfig
{
    public double? MaxMapGenRadiusInBlocks { get; set; } = null;
}

public class MapDistNerfModSystem : ModSystem
{
    private const string ConfigFileName = "mapdistnerf.json";
    private const string WorldConfigKey = "mapdistnerf:maxRadius";

    private Harmony? _harmony;

    private MapDistNerfConfig LoadConfig(ICoreAPI api)
    {
        MapDistNerfConfig? maybeConfig = null;
        try
        {
            maybeConfig = api.LoadModConfig<MapDistNerfConfig>(ConfigFileName);
        }
        catch (Exception ex)
        {
            api.Logger.Warning($"[{Mod.Info.ModID}] Failed to load {ConfigFileName}, using defaults: {ex.Message}");
        }

        if (maybeConfig != null) return maybeConfig;

        maybeConfig = new MapDistNerfConfig();
        api.StoreModConfig(maybeConfig, ConfigFileName);
        return maybeConfig;
    }

    public override void Start(ICoreAPI api)
    {
        var config = LoadConfig(api);

        if (api.Side == EnumAppSide.Server)
        {
            var serverRadius = config.MaxMapGenRadiusInBlocks ?? double.MaxValue;
            api.World.Config.SetDouble(WorldConfigKey, serverRadius);
        }
        else
        {
            var capi = api as ICoreClientAPI;
            capi!.Event.LevelFinalize += () =>
            {
                // this runs after server has sent its own max distance
                var serverMax = capi.World.Config.GetDouble(WorldConfigKey, double.MaxValue);
                var clientMax = config.MaxMapGenRadiusInBlocks ?? double.MaxValue;
                var computedMax = Math.Min(serverMax, clientMax);
                ChunkMapLayerDistancePatch.SquaredMaxDistance = computedMax * computedMax;
            };
            _harmony = new Harmony(Mod.Info.ModID);
            _harmony.PatchAll(Assembly.GetExecutingAssembly());
        }
    }

    public override void Dispose()
    {
        if (_harmony == null) return; // running on the server
        _harmony?.UnpatchAll(Mod.Info.ModID);
        ChunkMapLayerDistancePatch.Cleanup();
    }
}