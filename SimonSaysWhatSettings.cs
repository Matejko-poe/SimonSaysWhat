using ExileCore.Shared.Interfaces;
using ExileCore.Shared.Nodes;
using SharpDX;

namespace SimonSaysWhat;

public class SimonSaysWhatSettings : ISettings
{
    public ToggleNode Enable { get; set; } = new(false);
    public ColorNode NextTileColor { get; set; } = new Color(0, 255, 0, 30);
    public ColorNode UpcomingTileColor { get; set; } = new Color(255, 255, 0, 20);
    public ToggleNode OutlineOnly { get; set; } = new(false);
    public RangeNode<float> OutlineThickness { get; set; } = new(3f, 1f, 8f);
    public ToggleNode TextOverlay { get; set; } = new(true);
    public ToggleNode DrawInWorld { get; set; } = new(true);
    public ToggleNode DrawOnMap { get; set; } = new(true);
    public RangeNode<float> SectorRadius { get; set; } = new(98f, 40f, 300f);
    public RangeNode<float> MapSectorRadius { get; set; } = new(82f, 10f, 200f);
    public ToggleNode DebugMode { get; set; } = new(false);

    // Beam tracker settings
    public ToggleNode BeamTrackerEnable { get; set; } = new(true);
    public ColorNode BeamColor { get; set; } = new Color(255, 0, 0, 120);
    public RangeNode<float> BeamThickness { get; set; } = new(50f, 1f, 50f);
    public RangeNode<float> BeamLength { get; set; } = new(40f, 10f, 200f);

    // Path renderer settings
    public ToggleNode PathRendererEnable { get; set; } = new(true);
    public ColorNode PathColor { get; set; } = new Color(0, 200, 255, 180);
    public RangeNode<float> PathThickness { get; set; } = new(3f, 1f, 8f);
    public RangeNode<float> BeamSafetyMargin { get; set; } = new(8f, 1f, 15f);
    public RangeNode<float> TargetRadiusFromCenter { get; set; } = new(60f, 20f, 120f);
    public RangeNode<int> PathUpdateIntervalTicks { get; set; } = new(3, 1, 10);
    public RangeNode<float> DmgCircleExpansionTime { get; set; } = new(12.5f, 5f, 40f);
}
