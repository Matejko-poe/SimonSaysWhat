using System;
using System.Collections.Generic;
using ExileCore;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using ExileCore.Shared.Helpers;
using Vector2N = System.Numerics.Vector2;
using Vector3N = System.Numerics.Vector3;

namespace SimonSaysWhat;

public class SimonSaysWhat : BaseSettingsPlugin<SimonSaysWhatSettings>
{
    private enum Phase { Inactive, Watching, Repeating }

    private readonly Dictionary<string, int> _lastAnimIds = new();
    private readonly BeamTracker _beamTracker = new();
    private readonly PathRenderer _pathRenderer = new();

    private Entity _mavenEntity;
    private Phase _phase = Phase.Inactive;
    // Sequence stores tile rotations (float) instead of labels
    private readonly List<float> _sequence = new();
    private int _replayStep;
    private bool _isMavenArena;
    private string _mavenSkillDebug = "";
    private float _repeatingTimer;
    private float _watchingNoCastTimer;
    private float _timeSinceLastActivation;
    private string _lastTransitionDebug = "";
    // Cached tile scan from Tick for use in Render (no GetComponent in Render)
    private List<(uint Id, float Rotation, int AnimId)> _cachedTiles = new();
    // Map overlay state (cached from Tick)
    private bool? _largeMap;
    private Vector2N _mapCenter;
    private float _mapScale;
    private Vector2N _playerGridPos;
    private Render _playerRender;

    private const float ArenaCenterX = 229f;
    private const float ArenaCenterY = 229f;
    private const float GridToWorld = 250f / 23f;
    private const string RevealPlatformPath = "memory_game/arena_platform/reveal_platform";
    private const float SectorHalfAngle = MathF.PI / 3f; // 60 degrees = half of 120 degree sector
    private const float PlayerAngleOffset = 2f * MathF.PI / 3f; // +120 degrees to align grid coords with tile rotations
    private const float DrawAngleOffset = -PlayerAngleOffset + MathF.PI / 6f; // tile rotation → world angle for drawing
    private const float CameraAngle = 38.7f * MathF.PI / 180f;
    private static readonly float CameraAngleCos = MathF.Cos(CameraAngle);
    private static readonly float CameraAngleSin = MathF.Sin(CameraAngle);

    // Display label for a rotation (just for UI, not used for matching)
    private static string RotationToLabel(float rotation)
    {
        var normalized = ((rotation % (2 * MathF.PI)) + 2 * MathF.PI) % (2 * MathF.PI);
        if (normalized < 1.0f) return "A";
        if (normalized < 3.0f) return "B";
        return "C";
    }

    // Find which tile rotation is closest to a given angle
    private static float? FindClosestTileRotation(float angle, List<(uint Id, float Rotation, int AnimId)> tiles)
    {
        float? best = null;
        float bestDiff = float.MaxValue;
        foreach (var (_, rotation, _) in tiles)
        {
            var diff = MathF.Abs(angle - rotation);
            if (diff > MathF.PI) diff = 2 * MathF.PI - diff;
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = rotation;
            }
        }
        return bestDiff < SectorHalfAngle ? best : null;
    }

    // Check if two rotations refer to the same tile (within tolerance)
    private static bool SameRotation(float a, float b)
    {
        var diff = MathF.Abs(a - b);
        if (diff > MathF.PI) diff = 2 * MathF.PI - diff;
        return diff < 0.5f; // ~28 degrees tolerance — tiles are 120 degrees apart
    }

    private float? GetPlayerSectorRotation()
    {
        var pg = GameController.Player.GridPosNum;
        var dx = pg.X - ArenaCenterX;
        var dy = pg.Y - ArenaCenterY;
        var angle = MathF.Atan2(dy, dx) + PlayerAngleOffset;
        angle = ((angle % (2 * MathF.PI)) + 2 * MathF.PI) % (2 * MathF.PI);
        return FindClosestTileRotation(angle, _cachedTiles);
    }

    public SimonSaysWhat() { Name = "Simon Says What"; }

    public override bool Initialise() => true;

    public override void AreaChange(AreaInstance area)
    {
        _lastAnimIds.Clear();
        _mavenEntity = null;
        _phase = Phase.Inactive;
        _sequence.Clear();
        _replayStep = 0;

        var rawName = area?.Area?.Id;
        _isMavenArena = rawName != null && rawName.Contains("Maven", StringComparison.OrdinalIgnoreCase);
    }

    public override void EntityAdded(Entity entity)
    {
        var path = entity.Path;
        if (string.IsNullOrEmpty(path)) return;

        if (path.Contains("MavenBoss/TheMaven", StringComparison.Ordinal))
        {
            _mavenEntity = entity;
            _isMavenArena = true;
        }
    }

    public override void EntityRemoved(Entity entity)
    {
        if (_mavenEntity?.Id == entity.Id)
            _mavenEntity = null;
    }

    private List<(uint Id, float Rotation, int AnimId)> ScanTiles()
    {
        var tiles = new List<(uint, float, int)>();
        try
        {
            foreach (var entity in GameController.EntityListWrapper.ValidEntitiesByType[EntityType.Effect])
            {
                if (entity.Path != "Metadata/Effects/SleepableEffect")
                    continue;
                try
                {
                    var animated = entity.GetComponent<Animated>();
                    var bao = animated?.BaseAnimatedObjectEntity;
                    if (bao == null) continue;

                    var baoPath = bao.Path;
                    if (baoPath == null || !baoPath.Contains(RevealPlatformPath, StringComparison.Ordinal))
                        continue;

                    var pos = entity.GetComponent<Positioned>();
                    var rotation = pos?.Rotation ?? 0f;
                    var ac = bao.GetComponent<AnimationController>();
                    var animId = ac?.CurrentAnimationId ?? -1;

                    tiles.Add((entity.Id, rotation, animId));
                }
                catch { }
            }
        }
        catch { }
        return tiles;
    }

    public override Job Tick()
    {
        if (!Settings.Enable.Value || !GameController.InGame || !_isMavenArena)
            return null;

        // Find Maven if we don't have a valid reference
        if (_mavenEntity is not { IsValid: true })
        {
            foreach (var entity in GameController.EntityListWrapper.ValidEntitiesByType[EntityType.Monster])
            {
                if (entity.Path != null && entity.Path.Contains("MavenBoss/TheMaven", StringComparison.Ordinal))
                {
                    _mavenEntity = entity;
                    break;
                }
            }
        }

        // Detect Maven skill
        var isMavenCasting = false;
        _mavenSkillDebug = "no maven";
        if (_mavenEntity is { IsValid: true })
        {
            try
            {
                var actor = _mavenEntity.GetComponent<Actor>();
                var skillName = actor?.CurrentAction?.Skill?.Name;
                _mavenSkillDebug = skillName ?? "null";
                if (skillName != null && skillName.StartsWith("MavenMemoryGame", StringComparison.Ordinal))
                    isMavenCasting = true;
            }
            catch (Exception ex) { _mavenSkillDebug = $"err: {ex.GetType().Name}"; }
        }

        // Scan tiles and cache for Render (before phase transitions so we can check state)
        var tiles = ScanTiles();
        _cachedTiles = tiles;

        // Check if all tiles are idle (animId 6)

        // Phase transitions
        switch (_phase)
        {
            case Phase.Inactive:
                if (isMavenCasting)
                {
                    _phase = Phase.Watching;
                    _sequence.Clear();
                    _replayStep = 0;
                    _watchingNoCastTimer = 0;
                    _timeSinceLastActivation = 0;
                    _lastTransitionDebug = $"I→W: skill={_mavenSkillDebug}";
                }
                break;

            case Phase.Watching:
                // Transition to Repeating once we have steps AND no new activations for 2s
                if (_sequence.Count > 0 && _timeSinceLastActivation > 2000f)
                {
                    _phase = Phase.Repeating;
                    _replayStep = 0;
                    _repeatingTimer = 0;
                    _lastTransitionDebug = $"W→R: seq={_sequence.Count} idle={_timeSinceLastActivation:F0}ms";
                }
                else
                {
                    if (isMavenCasting)
                        _watchingNoCastTimer = 0;
                    else
                        _watchingNoCastTimer += (float)GameController.DeltaTime;

                    if (_watchingNoCastTimer > 15000f)
                    {
                        _lastTransitionDebug = "W→I: no cast 15s";
                        _phase = Phase.Inactive;
                    }
                }
                break;

            case Phase.Repeating:
                _repeatingTimer += (float)GameController.DeltaTime;
                if ((!isMavenCasting && _repeatingTimer > 2000f) || _replayStep >= _sequence.Count || _repeatingTimer > 30000f)
                {
                    _lastTransitionDebug = $"R→I: cast={isMavenCasting} step={_replayStep}/{_sequence.Count} timer={_repeatingTimer:F0}ms";
                    _phase = Phase.Inactive;
                    _sequence.Clear();
                }
                break;
        }

        // Edge detection — record tile rotation when it lights up (6→2)
        _timeSinceLastActivation += (float)GameController.DeltaTime;
        if (_phase == Phase.Watching)
        {
            foreach (var (_, rotation, animId) in tiles)
            {
                var label = RotationToLabel(rotation);
                var lastAnimId = _lastAnimIds.GetValueOrDefault(label, -1);
                if (lastAnimId == 6 && animId == 2)
                {
                    _sequence.Add(rotation);
                    _timeSinceLastActivation = 0;
                }
            }
        }

        // Replay — advance when a tile activates (6→5 = player stepped on it)
        // Loop until no more advancements (handles multiple tiles activating in one tick in any order)
        if (_phase == Phase.Repeating && _replayStep < _sequence.Count)
        {
            bool advanced;
            do
            {
                advanced = false;
                foreach (var (_, rotation, animId) in tiles)
                {
                    var label = RotationToLabel(rotation);
                    var lastAnimId = _lastAnimIds.GetValueOrDefault(label, -1);
                    if (lastAnimId == 6 && animId == 5 && SameRotation(rotation, _sequence[_replayStep]))
                    {
                        _replayStep++;
                        advanced = true;
                        break; // restart to check next step
                    }
                }
            } while (advanced && _replayStep < _sequence.Count);
        }

        // Update last anim IDs (keyed by rotation label for stability)
        foreach (var (_, rotation, animId) in tiles)
            _lastAnimIds[RotationToLabel(rotation)] = animId;

        // Beam tracking
        if (Settings.BeamTrackerEnable.Value)
            _beamTracker.Tick(GameController);

        // Path rendering — find safe path to next/first sector
        if (Settings.PathRendererEnable.Value &&
            ((_phase == Phase.Repeating && _replayStep < _sequence.Count) ||
             (_phase == Phase.Watching && _sequence.Count > 0)))
        {
            var targetRotation = _phase == Phase.Watching ? _sequence[0] : _sequence[_replayStep];

            // Build list of safe sector rotations: current + next step only
            var safeSectors = new List<float>();
            if (_phase == Phase.Watching)
            {
                // During Watching, player can be anywhere — safe to traverse current position's sector and the first step
                safeSectors.Add(_sequence[0]);
                // Also allow the sector the player is currently in
                var playerAngle = GetPlayerSectorRotation();
                if (playerAngle.HasValue && !SameRotation(playerAngle.Value, _sequence[0]))
                    safeSectors.Add(playerAngle.Value);
            }
            else
            {
                // During Repeating, current step sector is safe, plus the next one we're heading to
                safeSectors.Add(_sequence[_replayStep]);
                if (_replayStep > 0)
                    safeSectors.Add(_sequence[_replayStep - 1]); // sector we just came from
            }

            var dmgTimer = _phase == Phase.Repeating ? _repeatingTimer : 0f;
            _pathRenderer.Tick(Settings, _beamTracker, GameController.Player.GridPosNum, targetRotation, safeSectors, dmgTimer, GameController);
        }
        else
            _pathRenderer.ClearPath();

        // Cache player and map state for Render
        _playerGridPos = GameController.Player.GridPosNum;
        _playerRender = GameController.Player.GetComponent<Render>();
        var ingameUi = GameController.IngameState.IngameUi;
        var smallMiniMap = ingameUi.Map.SmallMiniMap;
        if (smallMiniMap.IsValid && smallMiniMap.IsVisibleLocal)
        {
            var mapRect = smallMiniMap.GetClientRectCache;
            _mapCenter = mapRect.Center.ToVector2Num();
            _largeMap = false;
            _mapScale = smallMiniMap.MapScale;
        }
        else if (ingameUi.Map.LargeMap.IsVisibleLocal)
        {
            var largeMapWindow = ingameUi.Map.LargeMap;
            _mapCenter = largeMapWindow.MapCenter;
            _largeMap = true;
            _mapScale = largeMapWindow.MapScale;
        }
        else
        {
            _largeMap = null;
        }

        return null;
    }

    public override void Render()
    {
        if (!Settings.Enable.Value || !GameController.InGame)
            return;

        if (!_isMavenArena)
            return;

        var hasSimonSaysWork = _phase != Phase.Inactive || Settings.DebugMode.Value;
        var hasBeamWork = Settings.BeamTrackerEnable.Value;
        var hasPathWork = Settings.PathRendererEnable.Value && _pathRenderer.Waypoints.Count > 0;
        if (!hasSimonSaysWork && !hasBeamWork && !hasPathWork)
            return;

        var camera = GameController.IngameState.Camera;
        var rect = GameController.Window.GetWindowRectangle() with { Location = new SharpDX.Vector2(0, 0) };

        ImGui.SetNextWindowSize(new Vector2N(rect.Width, rect.Height));
        ImGui.SetNextWindowPos(new Vector2N(rect.Left, rect.Top));
        ImGui.Begin(
            "simonsayswhat_overlay",
            ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoSavedSettings |
            ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoBackground
        );

        var drawList = ImGui.GetWindowDrawList();
        var data = GameController.IngameState.Data;
        var gridPos = new Vector2N(ArenaCenterX, ArenaCenterY);
        var terrainHeight = (float)data.GetTerrainHeightAt(gridPos);
        var arenaCenterWorld = new Vector3N(ArenaCenterX * GridToWorld, ArenaCenterY * GridToWorld, terrainHeight);
        var screenCenter = camera.WorldToScreen(arenaCenterWorld);

        var tiles = _cachedTiles;

        if (tiles.Count > 0 && (_phase == Phase.Watching || _phase == Phase.Repeating))
        {
            var outlineOnly = Settings.OutlineOnly.Value;
            var thickness = Settings.OutlineThickness.Value;

            // World drawing
            if (Settings.DrawInWorld.Value && screenCenter != Vector2N.Zero)
            {
                var worldRadius = Settings.SectorRadius.Value * GridToWorld;
                foreach (var (_, rotation, animId) in tiles)
                {
                    var color = GetTileColor(rotation, animId);
                    if (color == 0) continue;
                    if (outlineOnly)
                        DrawSectorWedgeOutline(drawList, camera, arenaCenterWorld, rotation, worldRadius, color, thickness);
                    else
                        DrawSectorWedge(drawList, camera, arenaCenterWorld, rotation, worldRadius, color);
                }

                if (Settings.DebugMode.Value)
                {
                    foreach (var (_, rotation, _) in tiles)
                        DrawSectorOutline(drawList, camera, arenaCenterWorld, rotation, worldRadius);
                }
            }

            // Map drawing
            if (Settings.DrawOnMap.Value && _largeMap != null && _playerRender != null)
            {
                foreach (var (_, rotation, animId) in tiles)
                {
                    var color = GetTileColor(rotation, animId);
                    if (color == 0) continue;
                    if (outlineOnly)
                        DrawSectorWedgeOnMapOutline(drawList, rotation, Settings.MapSectorRadius.Value, color, thickness, _playerGridPos, _playerRender);
                    else
                        DrawSectorWedgeOnMap(drawList, rotation, Settings.MapSectorRadius.Value, color, _playerGridPos, _playerRender);
                }
            }
        }

        // Beam drawing
        if (Settings.BeamTrackerEnable.Value)
            _beamTracker.Render(drawList, camera, Settings, GameController, _playerGridPos, _playerRender, _largeMap, _mapCenter, _mapScale);

        // Path drawing
        if (Settings.PathRendererEnable.Value)
            _pathRenderer.Render(drawList, camera, Settings, GameController, _playerGridPos, _playerRender, _largeMap, _mapCenter, _mapScale);

        // Text overlay — Repeating
        if (Settings.TextOverlay.Value && _phase == Phase.Repeating && _sequence.Count > 0)
        {
            var step = Math.Min(_replayStep + 1, _sequence.Count);
            var nextLabel = _replayStep < _sequence.Count ? RotationToLabel(_sequence[_replayStep]) : "done";
            var text = $"Step {step}/{_sequence.Count}: {nextLabel}";
            var textSize = ImGui.CalcTextSize(text);
            var textPos = new Vector2N(rect.Width / 2f - textSize.X / 2f, rect.Height * 0.15f);
            var padding = new Vector2N(12, 6);
            drawList.AddRectFilled(textPos - padding, textPos + textSize + padding, 0xCC000000, 6f);
            drawList.AddText(textPos, 0xFFFFFFFF, text);
        }

        // Text overlay — Watching
        if (Settings.TextOverlay.Value && _phase == Phase.Watching && _sequence.Count > 0)
        {
            var seqLabels = new List<string>();
            foreach (var rot in _sequence) seqLabels.Add(RotationToLabel(rot));
            var text = $"Watching: {string.Join(" > ", seqLabels)}";
            var textSize = ImGui.CalcTextSize(text);
            var textPos = new Vector2N(rect.Width / 2f - textSize.X / 2f, rect.Height * 0.15f);
            var padding = new Vector2N(12, 6);
            drawList.AddRectFilled(textPos - padding, textPos + textSize + padding, 0xCC000000, 6f);
            drawList.AddText(textPos, 0xFFFFDD00, text);
        }

        // Debug
        if (Settings.DebugMode.Value)
        {
            var y = 60f;
            drawList.AddText(new Vector2N(20, y), 0xFFFFFFFF, "[SimonSaysWhat Debug]"); y += 20;
            drawList.AddText(new Vector2N(20, y), 0xFFFFFFFF, $"Phase: {_phase}"); y += 20;

            var seqStr = string.Join(", ", _sequence.ConvertAll(r => $"{RotationToLabel(r)}({r:F2})"));
            drawList.AddText(new Vector2N(20, y), 0xFFFFFFFF, $"Sequence: [{seqStr}]"); y += 20;
            drawList.AddText(new Vector2N(20, y), 0xFFFFFFFF, $"ReplayStep: {_replayStep}"); y += 20;
            drawList.AddText(new Vector2N(20, y), 0xFFFFFFFF, $"Maven skill: {_mavenSkillDebug} | seq: {_sequence.Count} | sinceAct: {_timeSinceLastActivation:F0}ms"); y += 20;
            drawList.AddText(new Vector2N(20, y), 0xFFFFFFFF, $"Last transition: {_lastTransitionDebug}"); y += 20;
            drawList.AddText(new Vector2N(20, y), 0xFFFFFFFF, $"Maven: {(_mavenEntity is { IsValid: true } ? "valid" : "none")}"); y += 20;

            var dbgPlayer = GameController.Player;
            if (dbgPlayer is { IsValid: true })
            {
                var pg = dbgPlayer.GridPosNum;
                var pdx = pg.X - ArenaCenterX;
                var pdy = pg.Y - ArenaCenterY;
                var pAngle = MathF.Atan2(pdy, pdx) + PlayerAngleOffset;
                pAngle = ((pAngle % (2 * MathF.PI)) + 2 * MathF.PI) % (2 * MathF.PI);
                var pDist = MathF.Sqrt(pdx * pdx + pdy * pdy);
                // Find closest tile to show which sector player is in
                var closestTile = FindClosestTileRotation(pAngle, tiles);
                var playerSector = closestTile.HasValue ? RotationToLabel(closestTile.Value) : "?";
                drawList.AddText(new Vector2N(20, y), 0xFFFFFFFF, $"Player: angle={pAngle:F2} dist={pDist:F0} sector={playerSector}"); y += 20;
            }

            drawList.AddText(new Vector2N(20, y), 0xFFFFFFFF, $"Tiles: {tiles.Count}"); y += 20;
            foreach (var (_, rotation, animId) in tiles)
            {
                var label = RotationToLabel(rotation);
                var lastAnim = _lastAnimIds.GetValueOrDefault(label, -1);
                drawList.AddText(new Vector2N(20, y), 0xFFFFFFFF, $"  {label}: rot={rotation:F3} animId={animId} last={lastAnim}"); y += 18;
            }
        }

        ImGui.End();
    }

    private uint GetTileColor(float rotation, int animId)
    {
        var showUpcoming = !Settings.OutlineOnly.Value;
        switch (_phase)
        {
            case Phase.Watching:
                if (_sequence.Count > 0 && SameRotation(rotation, _sequence[0]))
                    return Settings.NextTileColor.Value.ToImgui();
                if (showUpcoming && _sequence.Count > 1 && SameRotation(rotation, _sequence[1]))
                    return Settings.UpcomingTileColor.Value.ToImgui();
                return 0;

            case Phase.Repeating:
                if (_replayStep < _sequence.Count && SameRotation(rotation, _sequence[_replayStep]))
                    return Settings.NextTileColor.Value.ToImgui();
                if (showUpcoming && _replayStep + 1 < _sequence.Count && SameRotation(rotation, _sequence[_replayStep + 1]))
                    return Settings.UpcomingTileColor.Value.ToImgui();
                return 0;

            default:
                return 0;
        }
    }


    private static void DrawSectorOutline(ImDrawListPtr drawList, Camera camera,
        Vector3N arenaCenter, float tileRotation, float radius)
    {
        const int arcSegments = 12;
        const float sectorAngle = MathF.PI * 2f / 3f;
        var halfSector = sectorAngle / 2f;
        var worldRotation = tileRotation + DrawAngleOffset;

        var screenCenter = camera.WorldToScreen(arenaCenter);
        if (screenCenter == Vector2N.Zero) return;

        var arcPoints = new Vector2N[arcSegments + 1];
        for (int i = 0; i <= arcSegments; i++)
        {
            var angle = worldRotation - halfSector + sectorAngle * i / arcSegments;
            var worldPos = arenaCenter + new Vector3N(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius, 0);
            arcPoints[i] = camera.WorldToScreen(worldPos);
        }

        const uint outlineColor = 0xFFFFFFFF; // white
        // Draw radial lines from center to sector edges
        if (arcPoints[0] != Vector2N.Zero)
            drawList.AddLine(screenCenter, arcPoints[0], outlineColor, 2f);
        if (arcPoints[arcSegments] != Vector2N.Zero)
            drawList.AddLine(screenCenter, arcPoints[arcSegments], outlineColor, 2f);
        // Draw arc
        for (int i = 0; i < arcSegments; i++)
        {
            if (arcPoints[i] == Vector2N.Zero || arcPoints[i + 1] == Vector2N.Zero) continue;
            drawList.AddLine(arcPoints[i], arcPoints[i + 1], outlineColor, 2f);
        }

        // Label in the middle of the sector
        var midAngle = worldRotation;
        var labelWorldPos = arenaCenter + new Vector3N(MathF.Cos(midAngle) * radius * 0.6f, MathF.Sin(midAngle) * radius * 0.6f, 0);
        var labelScreenPos = camera.WorldToScreen(labelWorldPos);
        if (labelScreenPos != Vector2N.Zero)
        {
            var label = RotationToLabel(tileRotation);
            var textSize = ImGui.CalcTextSize(label);
            drawList.AddText(labelScreenPos - textSize * 0.5f, 0xFFFFFFFF, label);
        }
    }

    private static void DrawSectorWedge(ImDrawListPtr drawList, Camera camera,
        Vector3N arenaCenter, float tileRotation, float radius, uint color)
    {
        const int arcSegments = 12;
        const float sectorAngle = MathF.PI * 2f / 3f;
        var halfSector = sectorAngle / 2f;
        // Convert tile rotation to world-space angle (inverse of player angle offset)
        var worldRotation = tileRotation + DrawAngleOffset;

        var screenCenter = camera.WorldToScreen(arenaCenter);
        if (screenCenter == Vector2N.Zero) return;

        var polyPoints = new Vector2N[arcSegments + 2];
        polyPoints[0] = screenCenter;
        var allValid = true;
        for (int i = 0; i <= arcSegments; i++)
        {
            var angle = worldRotation - halfSector + sectorAngle * i / arcSegments;
            var worldPos = arenaCenter + new Vector3N(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius, 0);
            polyPoints[i + 1] = camera.WorldToScreen(worldPos);
            if (polyPoints[i + 1] == Vector2N.Zero) allValid = false;
        }

        if (allValid)
            drawList.AddConvexPolyFilled(in polyPoints[0], polyPoints.Length, color);
    }

    private static void DrawSectorWedgeOutline(ImDrawListPtr drawList, Camera camera,
        Vector3N arenaCenter, float tileRotation, float radius, uint color, float thickness)
    {
        const int arcSegments = 12;
        const float sectorAngle = MathF.PI * 2f / 3f;
        var halfSector = sectorAngle / 2f;
        var worldRotation = tileRotation + DrawAngleOffset;

        var screenCenter = camera.WorldToScreen(arenaCenter);
        if (screenCenter == Vector2N.Zero) return;

        // Closed polyline: center → arc → center
        var polyPoints = new Vector2N[arcSegments + 3];
        polyPoints[0] = screenCenter;
        var allValid = true;
        for (int i = 0; i <= arcSegments; i++)
        {
            var angle = worldRotation - halfSector + sectorAngle * i / arcSegments;
            var worldPos = arenaCenter + new Vector3N(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius, 0);
            polyPoints[i + 1] = camera.WorldToScreen(worldPos);
            if (polyPoints[i + 1] == Vector2N.Zero) allValid = false;
        }
        polyPoints[arcSegments + 2] = screenCenter;

        // Make color fully opaque for outlines
        color = color | 0xFF000000;

        if (allValid)
            StrokePolyline(drawList, polyPoints, color, thickness);
    }

    private void DrawSectorWedgeOnMap(ImDrawListPtr drawList, float tileRotation, float radius,
        uint color, Vector2N playerGridPos, Render playerRender)
    {
        const int arcSegments = 12;
        const float sectorAngle = MathF.PI * 2f / 3f;
        var halfSector = sectorAngle / 2f;
        var worldRotation = tileRotation + DrawAngleOffset;

        var arenaGridPos = new Vector2N(ArenaCenterX, ArenaCenterY);
        var mapCenter = GridToMapPos(arenaGridPos, playerGridPos, playerRender);

        var polyPoints = new Vector2N[arcSegments + 2];
        polyPoints[0] = mapCenter;
        for (int i = 0; i <= arcSegments; i++)
        {
            var angle = worldRotation - halfSector + sectorAngle * i / arcSegments;
            var offsetGrid = arenaGridPos + new Vector2N(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius);
            polyPoints[i + 1] = GridToMapPos(offsetGrid, playerGridPos, playerRender);
        }

        drawList.AddConvexPolyFilled(in polyPoints[0], polyPoints.Length, color);
    }

    private void DrawSectorWedgeOnMapOutline(ImDrawListPtr drawList, float tileRotation, float radius,
        uint color, float thickness, Vector2N playerGridPos, Render playerRender)
    {
        const int arcSegments = 12;
        const float sectorAngle = MathF.PI * 2f / 3f;
        var halfSector = sectorAngle / 2f;
        var worldRotation = tileRotation + DrawAngleOffset;

        var arenaGridPos = new Vector2N(ArenaCenterX, ArenaCenterY);
        var mapCenter = GridToMapPos(arenaGridPos, playerGridPos, playerRender);

        // Closed polyline: center → arc → center
        var polyPoints = new Vector2N[arcSegments + 3];
        polyPoints[0] = mapCenter;
        for (int i = 0; i <= arcSegments; i++)
        {
            var angle = worldRotation - halfSector + sectorAngle * i / arcSegments;
            var offsetGrid = arenaGridPos + new Vector2N(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius);
            polyPoints[i + 1] = GridToMapPos(offsetGrid, playerGridPos, playerRender);
        }
        polyPoints[arcSegments + 2] = mapCenter;

        color = color | 0xFF000000;

        StrokePolyline(drawList, polyPoints, color, thickness);
    }

    private static void StrokePolyline(ImDrawListPtr drawList, Vector2N[] points, uint color, float thickness)
    {
        for (int i = 0; i < points.Length - 1; i++)
            drawList.AddLine(points[i], points[i + 1], color, thickness);
    }

    private Vector2N GridToMapPos(Vector2N gridPos, Vector2N playerGridPos, Render playerRender)
    {
        var delta = gridPos - playerGridPos;
        var playerHeight = -playerRender.UnclampedHeight;
        var terrainHeight = GameController.IngameState.Data.GetTerrainHeightAt(gridPos);
        var deltaZ = (playerHeight + terrainHeight) * PoeMapExtension.WorldToGridConversion;
        return _mapCenter + DeltaInWorldToMinimapDelta(delta, deltaZ);
    }

    private Vector2N DeltaInWorldToMinimapDelta(Vector2N delta, float deltaZ)
    {
        return _mapScale * Vector2N.Multiply(
            new Vector2N(delta.X - delta.Y, deltaZ - (delta.X + delta.Y)),
            new Vector2N(CameraAngleCos, CameraAngleSin));
    }
}
