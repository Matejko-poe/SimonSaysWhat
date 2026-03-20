using System;
using System.Collections.Generic;
using ExileCore;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Helpers;
using ImGuiNET;
using Vector2N = System.Numerics.Vector2;
using Vector3N = System.Numerics.Vector3;

namespace SimonSaysWhat;

public class PathRenderer
{
    private const float GridToWorld = 250f / 23f;
    private const float CameraAngle = 38.7f * MathF.PI / 180f;
    private static readonly float CameraAngleCos = MathF.Cos(CameraAngle);
    private static readonly float CameraAngleSin = MathF.Sin(CameraAngle);

    private const float ArenaCenterX = 229f;
    private const float ArenaCenterY = 229f;
    private const int GridSize = 300;
    private const int GridOffset = 79; // arena center (229) - grid half (150) = 79
    private const float ArenaRadius = 84f;
    private const float CenterDangerRadius = 20f;

    private static readonly (int dx, int dy, float cost)[] Neighbors =
    {
        (0, 1, 1f), (1, 0, 1f), (0, -1, 1f), (-1, 0, 1f),
        (1, 1, 1.414f), (1, -1, 1.414f), (-1, 1, 1.414f), (-1, -1, 1.414f)
    };

    private List<Vector2N> _cachedPath = new();
    private bool _pathBlocked;
    private int _tickCounter;
    private float _cachedExpandingRadius;

    public IReadOnlyList<Vector2N> Waypoints => _cachedPath;
    public bool IsPathBlocked => _pathBlocked;

    public void Tick(SimonSaysWhatSettings settings, BeamTracker beamTracker,
        Vector2N playerGridPos, float nextSectorRotation, IReadOnlyList<float> safeSectorRotations,
        float repeatingTimerMs, GameController gc)
    {
        if (!settings.PathRendererEnable.Value)
        {
            _cachedPath.Clear();
            _pathBlocked = false;
            return;
        }

        _tickCounter++;
        if (_tickCounter < settings.PathUpdateIntervalTicks.Value)
            return;
        _tickCounter = 0;

        // Calculate expanding danger radius (starts from 0, grows to arena edge)
        var expansionFraction = Math.Clamp(repeatingTimerMs / (settings.DmgCircleExpansionTime.Value * 1000f), 0f, 1f);
        _cachedExpandingRadius = expansionFraction * ArenaRadius;

        var target = SectorTargetPosition(nextSectorRotation, settings.TargetRadiusFromCenter.Value);
        var obstacles = BuildObstacleGrid(beamTracker.CachedBeams, settings.BeamLength.Value,
            settings.BeamSafetyMargin.Value, safeSectorRotations, _cachedExpandingRadius);

        var startCell = WorldToGrid(playerGridPos);
        var targetCell = WorldToGrid(target);

        // Clamp to grid bounds
        startCell = ClampToGrid(startCell);
        targetCell = ClampToGrid(targetCell);

        // Ensure start/target are not blocked
        if (obstacles[startCell.x, startCell.y])
            ClearAround(obstacles, startCell, 2);
        if (obstacles[targetCell.x, targetCell.y])
            ClearAround(obstacles, targetCell, 2);

        var rawPath = FindPathAStar(obstacles, startCell, targetCell);
        if (rawPath == null)
        {
            _pathBlocked = true;
            _cachedPath.Clear();
            return;
        }

        _pathBlocked = false;

        // Convert to grid world coords and simplify
        var gridPath = new List<Vector2N>(rawPath.Count);
        foreach (var (gx, gy) in rawPath)
            gridPath.Add(new Vector2N(gx + GridOffset, gy + GridOffset));

        _cachedPath = SimplifyPath(gridPath, 1.5f);
    }

    public void ClearPath()
    {
        _cachedPath.Clear();
        _pathBlocked = false;
        _cachedExpandingRadius = 0;
    }

    public void Render(ImDrawListPtr drawList, Camera camera, SimonSaysWhatSettings settings,
        GameController gc, Vector2N playerGridPos, Render playerRender, bool? largeMap,
        Vector2N mapCenter, float mapScale)
    {
        // Draw expanding danger circle
        if (settings.PathRendererEnable.Value && _cachedExpandingRadius > 0)
            DrawDangerCircle(drawList, camera, settings, gc, playerGridPos, playerRender, largeMap, mapCenter, mapScale);

        if (!settings.PathRendererEnable.Value || _cachedPath.Count < 2)
        {
            if (_pathBlocked)
                DrawBlockedWarning(drawList, gc);
            return;
        }

        var color = settings.PathColor.Value.ToImgui();
        var thickness = settings.PathThickness.Value;

        // World drawing
        if (settings.DrawInWorld.Value)
        {
            for (int i = 0; i < _cachedPath.Count - 1; i++)
            {
                var startGrid = _cachedPath[i];
                var endGrid = _cachedPath[i + 1];
                var terrainHeight = (float)gc.IngameState.Data.GetTerrainHeightAt(startGrid);
                var startWorld = new Vector3N(startGrid.X * GridToWorld, startGrid.Y * GridToWorld, terrainHeight);
                var endWorld = new Vector3N(endGrid.X * GridToWorld, endGrid.Y * GridToWorld, terrainHeight);
                var screenStart = camera.WorldToScreen(startWorld);
                var screenEnd = camera.WorldToScreen(endWorld);
                if (screenStart != Vector2N.Zero && screenEnd != Vector2N.Zero)
                    drawList.AddLine(screenStart, screenEnd, color, thickness);
            }
        }

        // Map drawing
        if (settings.DrawOnMap.Value && largeMap != null && playerRender != null)
        {
            for (int i = 0; i < _cachedPath.Count - 1; i++)
            {
                var mapStart = GridToMapPos(_cachedPath[i], playerGridPos, playerRender, gc, mapCenter, mapScale);
                var mapEnd = GridToMapPos(_cachedPath[i + 1], playerGridPos, playerRender, gc, mapCenter, mapScale);
                drawList.AddLine(mapStart, mapEnd, color, thickness);
            }
        }

        if (_pathBlocked)
            DrawBlockedWarning(drawList, gc);
    }

    private void DrawDangerCircle(ImDrawListPtr drawList, Camera camera, SimonSaysWhatSettings settings,
        GameController gc, Vector2N playerGridPos, Render playerRender, bool? largeMap,
        Vector2N mapCenter, float mapScale)
    {
        const int segments = 32;
        const uint dangerColor = 0x600000FF; // semi-transparent red (ABGR)
        const float dangerThickness = 2f;
        var arenaCenter = new Vector2N(ArenaCenterX, ArenaCenterY);
        var radius = _cachedExpandingRadius;

        // World drawing
        if (settings.DrawInWorld.Value)
        {
            var terrainHeight = (float)gc.IngameState.Data.GetTerrainHeightAt(arenaCenter);
            var prevScreen = Vector2N.Zero;
            for (int i = 0; i <= segments; i++)
            {
                var angle = 2f * MathF.PI * i / segments;
                var gridPos = arenaCenter + new Vector2N(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius);
                var worldPos = new Vector3N(gridPos.X * GridToWorld, gridPos.Y * GridToWorld, terrainHeight);
                var screen = camera.WorldToScreen(worldPos);
                if (i > 0 && prevScreen != Vector2N.Zero && screen != Vector2N.Zero)
                    drawList.AddLine(prevScreen, screen, dangerColor, dangerThickness);
                prevScreen = screen;
            }
        }

        // Map drawing
        if (settings.DrawOnMap.Value && largeMap != null && playerRender != null)
        {
            var prevMap = Vector2N.Zero;
            for (int i = 0; i <= segments; i++)
            {
                var angle = 2f * MathF.PI * i / segments;
                var gridPos = arenaCenter + new Vector2N(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius);
                var mapPos = GridToMapPos(gridPos, playerGridPos, playerRender, gc, mapCenter, mapScale);
                if (i > 0)
                    drawList.AddLine(prevMap, mapPos, dangerColor, dangerThickness);
                prevMap = mapPos;
            }
        }
    }

    private static void DrawBlockedWarning(ImDrawListPtr drawList, GameController gc)
    {
        var text = "NO SAFE PATH";
        var textSize = ImGui.CalcTextSize(text);
        var rect = gc.Window.GetWindowRectangle();
        var textPos = new Vector2N(rect.Width / 2f - textSize.X / 2f, rect.Height * 0.20f);
        var padding = new Vector2N(12, 6);
        drawList.AddRectFilled(textPos - padding, textPos + textSize + padding, 0xCC000000, 6f);
        drawList.AddText(textPos, 0xFF0000FF, text);
    }

    private static Vector2N SectorTargetPosition(float tileRotation, float radius)
    {
        // Same offset used in SimonSaysWhat.cs for drawing
        const float drawAngleOffset = -(2f * MathF.PI / 3f) + MathF.PI / 6f;
        var angle = tileRotation + drawAngleOffset;
        return new Vector2N(ArenaCenterX + MathF.Cos(angle) * radius, ArenaCenterY + MathF.Sin(angle) * radius);
    }

    private static (int x, int y) WorldToGrid(Vector2N worldGridPos)
    {
        return ((int)(worldGridPos.X - GridOffset), (int)(worldGridPos.Y - GridOffset));
    }

    private static (int x, int y) ClampToGrid((int x, int y) cell)
    {
        return (Math.Clamp(cell.x, 0, GridSize - 1), Math.Clamp(cell.y, 0, GridSize - 1));
    }

    private static void ClearAround(bool[,] grid, (int x, int y) center, int radius)
    {
        for (int dx = -radius; dx <= radius; dx++)
        for (int dy = -radius; dy <= radius; dy++)
        {
            var nx = center.x + dx;
            var ny = center.y + dy;
            if (nx >= 0 && nx < GridSize && ny >= 0 && ny < GridSize)
                grid[nx, ny] = false;
        }
    }

    private bool[,] BuildObstacleGrid(IReadOnlyList<(Vector2N GridPos, float Rotation)> beams,
        float beamLength, float safetyMargin, IReadOnlyList<float> safeSectorRotations,
        float expandingRadius)
    {
        const float drawAngleOffset = -(2f * MathF.PI / 3f) + MathF.PI / 6f;
        const float sectorHalfAngle = MathF.PI / 3f; // 60 degrees = half of 120 degree sector

        // Precompute safe sector angles in world space
        var safeAngles = new List<float>(safeSectorRotations.Count);
        foreach (var rot in safeSectorRotations)
        {
            var a = rot + drawAngleOffset;
            // Normalize to [0, 2π)
            a = ((a % (2f * MathF.PI)) + 2f * MathF.PI) % (2f * MathF.PI);
            safeAngles.Add(a);
        }

        var grid = new bool[GridSize, GridSize];
        var centerX = ArenaCenterX - GridOffset;
        var centerY = ArenaCenterY - GridOffset;
        var arenaRadiusSq = ArenaRadius * ArenaRadius;

        // Mark cells outside arena, near center (expanding kill zone), or in dangerous sectors as blocked
        var effectiveRadius = MathF.Max(expandingRadius, CenterDangerRadius);
        var centerDangerSq = effectiveRadius * effectiveRadius;
        for (int x = 0; x < GridSize; x++)
        for (int y = 0; y < GridSize; y++)
        {
            var dx = x - centerX;
            var dy = y - centerY;
            var distSq = dx * dx + dy * dy;
            if (distSq > arenaRadiusSq || distSq < centerDangerSq)
            {
                grid[x, y] = true;
                continue;
            }

            // Check if cell is in a dangerous (non-safe) sector
            if (safeAngles.Count > 0 && distSq > centerDangerSq)
            {
                var cellAngle = MathF.Atan2(dy, dx);
                cellAngle = ((cellAngle % (2f * MathF.PI)) + 2f * MathF.PI) % (2f * MathF.PI);

                bool inSafeSector = false;
                foreach (var safeAngle in safeAngles)
                {
                    var diff = MathF.Abs(cellAngle - safeAngle);
                    if (diff > MathF.PI) diff = 2f * MathF.PI - diff;
                    if (diff < sectorHalfAngle)
                    {
                        inSafeSector = true;
                        break;
                    }
                }
                if (!inSafeSector)
                    grid[x, y] = true;
            }
        }

        // Rasterize beams
        var margin = (int)MathF.Ceiling(safetyMargin);
        foreach (var (gridPos, rotation) in beams)
        {
            var adjusted = rotation - MathF.PI / 2f;
            var bx = MathF.Cos(adjusted) * beamLength;
            var by = MathF.Sin(adjusted) * beamLength;
            var startGrid = WorldToGrid(gridPos);
            var endGrid = WorldToGrid(gridPos + new Vector2N(bx, by));
            RasterizeBeamLine(grid, startGrid, endGrid, margin);
        }

        return grid;
    }

    private static void RasterizeBeamLine(bool[,] grid, (int x, int y) start, (int x, int y) end, int margin)
    {
        // Bresenham's line algorithm with dilation
        int x0 = start.x, y0 = start.y, x1 = end.x, y1 = end.y;
        int dx = Math.Abs(x1 - x0), dy = Math.Abs(y1 - y0);
        int sx = x0 < x1 ? 1 : -1, sy = y0 < y1 ? 1 : -1;
        int err = dx - dy;

        while (true)
        {
            // Dilate around current point
            for (int mx = -margin; mx <= margin; mx++)
            for (int my = -margin; my <= margin; my++)
            {
                var nx = x0 + mx;
                var ny = y0 + my;
                if (nx >= 0 && nx < GridSize && ny >= 0 && ny < GridSize)
                    grid[nx, ny] = true;
            }

            if (x0 == x1 && y0 == y1) break;
            int e2 = 2 * err;
            if (e2 > -dy) { err -= dy; x0 += sx; }
            if (e2 < dx) { err += dx; y0 += sy; }
        }
    }

    private static List<(int x, int y)> FindPathAStar(bool[,] obstacles, (int x, int y) start, (int x, int y) target)
    {
        var heap = new BinaryHeap<float, (int x, int y)>();
        var cameFrom = new Dictionary<(int, int), (int, int)>();
        var gScore = new Dictionary<(int, int), float>();

        gScore[start] = 0;
        heap.Add(Heuristic(start, target), start);

        while (heap.TryRemoveTop(out var top))
        {
            var current = top.Value;
            if (current == target)
                return ReconstructPath(cameFrom, current, start);

            var currentG = gScore.GetValueOrDefault(current, float.PositiveInfinity);

            foreach (var (dx, dy, cost) in Neighbors)
            {
                var nx = current.x + dx;
                var ny = current.y + dy;
                if (nx < 0 || nx >= GridSize || ny < 0 || ny >= GridSize) continue;
                if (obstacles[nx, ny]) continue;

                var neighbor = (nx, ny);
                var tentativeG = currentG + cost;
                if (tentativeG < gScore.GetValueOrDefault(neighbor, float.PositiveInfinity))
                {
                    cameFrom[neighbor] = current;
                    gScore[neighbor] = tentativeG;
                    heap.Add(tentativeG + Heuristic(neighbor, target), neighbor);
                }
            }
        }

        return null; // no path found
    }

    private static float Heuristic((int x, int y) a, (int x, int y) b)
    {
        var dx = a.x - b.x;
        var dy = a.y - b.y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private static List<(int x, int y)> ReconstructPath(Dictionary<(int, int), (int, int)> cameFrom,
        (int x, int y) current, (int x, int y) start)
    {
        var path = new List<(int, int)> { current };
        while (current != start)
        {
            current = cameFrom[current];
            path.Add(current);
        }
        path.Reverse();
        return path;
    }

    private static List<Vector2N> SimplifyPath(List<Vector2N> points, float tolerance)
    {
        if (points.Count <= 2) return points;
        var result = new List<Vector2N> { points[0] };
        RDPSimplify(points, 0, points.Count - 1, tolerance, result);
        result.Add(points[^1]);
        return result;
    }

    private static void RDPSimplify(List<Vector2N> points, int start, int end, float tolerance, List<Vector2N> result)
    {
        if (end - start < 2) return;

        float maxDist = 0;
        int maxIndex = start;
        var lineStart = points[start];
        var lineEnd = points[end];

        for (int i = start + 1; i < end; i++)
        {
            var dist = PerpendicularDistance(points[i], lineStart, lineEnd);
            if (dist > maxDist)
            {
                maxDist = dist;
                maxIndex = i;
            }
        }

        if (maxDist > tolerance)
        {
            RDPSimplify(points, start, maxIndex, tolerance, result);
            result.Add(points[maxIndex]);
            RDPSimplify(points, maxIndex, end, tolerance, result);
        }
    }

    private static float PerpendicularDistance(Vector2N point, Vector2N lineStart, Vector2N lineEnd)
    {
        var line = lineEnd - lineStart;
        var len = line.Length();
        if (len < 0.001f) return (point - lineStart).Length();
        return MathF.Abs(line.X * (lineStart.Y - point.Y) - line.Y * (lineStart.X - point.X)) / len;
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
