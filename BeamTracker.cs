using System;
using System.Collections.Generic;
using ExileCore;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using ExileCore.Shared.Helpers;
using ImGuiNET;
using Vector2N = System.Numerics.Vector2;
using Vector3N = System.Numerics.Vector3;

namespace SimonSaysWhat;

public class BeamTracker
{
    private const float GridToWorld = 250f / 23f;
    private const float CameraAngle = 38.7f * MathF.PI / 180f;
    private static readonly float CameraAngleCos = MathF.Cos(CameraAngle);
    private static readonly float CameraAngleSin = MathF.Sin(CameraAngle);

    public IReadOnlyList<(Vector2N GridPos, float Rotation)> CachedBeams => _cachedBeams;
    private List<(Vector2N GridPos, float Rotation)> _cachedBeams = new();

    public void Tick(GameController gc)
    {
        var beams = new List<(Vector2N, float)>();
        try
        {
            foreach (var entity in gc.EntityListWrapper.ValidEntitiesByType[EntityType.Effect])
            {
                if (entity.Path != "Metadata/Effects/SleepableBeamEffect")
                    continue;
                try
                {
                    var pos = entity.GetComponent<Positioned>();
                    if (pos == null) continue;
                    beams.Add((entity.GridPosNum, pos.Rotation));
                }
                catch { }
            }
        }
        catch { }
        _cachedBeams = beams;
    }

    public void Render(ImDrawListPtr drawList, Camera camera, SimonSaysWhatSettings settings,
        GameController gc, Vector2N playerGridPos, Render playerRender, bool? largeMap,
        Vector2N mapCenter, float mapScale)
    {
        if (_cachedBeams.Count == 0) return;

        var color = settings.BeamColor.Value.ToImgui();
        var thickness = settings.BeamThickness.Value;
        var length = settings.BeamLength.Value;

        foreach (var (gridPos, rotation) in _cachedBeams)
        {
            var adjusted = rotation - MathF.PI / 2f;
            var dx = MathF.Cos(adjusted) * length;
            var dy = MathF.Sin(adjusted) * length;
            var startGrid = gridPos;
            var endGrid = gridPos + new Vector2N(dx, dy);

            // World drawing
            if (settings.DrawInWorld.Value)
            {
                var terrainHeight = (float)gc.IngameState.Data.GetTerrainHeightAt(startGrid);
                var startWorld = new Vector3N(startGrid.X * GridToWorld, startGrid.Y * GridToWorld, terrainHeight);
                var endWorld = new Vector3N(endGrid.X * GridToWorld, endGrid.Y * GridToWorld, terrainHeight);
                var screenStart = camera.WorldToScreen(startWorld);
                var screenEnd = camera.WorldToScreen(endWorld);
                if (screenStart != Vector2N.Zero && screenEnd != Vector2N.Zero)
                    drawList.AddLine(screenStart, screenEnd, color, thickness);
            }

            // Map drawing
            if (settings.DrawOnMap.Value && largeMap != null && playerRender != null)
            {
                var mapStart = GridToMapPos(startGrid, playerGridPos, playerRender, gc, mapCenter, mapScale);
                var mapEnd = GridToMapPos(endGrid, playerGridPos, playerRender, gc, mapCenter, mapScale);
                drawList.AddLine(mapStart, mapEnd, color, thickness);
            }
        }
    }

    private static Vector2N GridToMapPos(Vector2N gridPos, Vector2N playerGridPos, Render playerRender,
        GameController gc, Vector2N mapCenter, float mapScale)
    {
        var delta = gridPos - playerGridPos;
        var playerHeight = -playerRender.UnclampedHeight;
        var terrainHeight = gc.IngameState.Data.GetTerrainHeightAt(gridPos);
        var deltaZ = (playerHeight + terrainHeight) * PoeMapExtension.WorldToGridConversion;
        return mapCenter + mapScale * Vector2N.Multiply(
            new Vector2N(delta.X - delta.Y, deltaZ - (delta.X + delta.Y)),
            new Vector2N(CameraAngleCos, CameraAngleSin));
    }
}
