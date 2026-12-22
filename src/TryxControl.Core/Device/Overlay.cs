using TryxControl.Core.Wire;

namespace TryxControl.Core.Device;

/// <summary>Metrics the PANORAMA overlay can show (group and label ids of the vendor layout, wire v1).</summary>
public sealed record OverlayMetric(string Key, string Title, string Unit, uint GroupId, uint TitleId, uint ValueId, uint UnitId, bool DateTime = false)
{
    public static readonly OverlayMetric CpuTemperature = new("cpu_temp", "CPU TEMP", "°C", 100, 101, 102, 103);
    public static readonly OverlayMetric CpuUsage = new("cpu_usage", "CPU Usage", "%", 102, 107, 108, 109);
    public static readonly OverlayMetric GpuTemperature = new("gpu_temp", "GPU TEMP", "°C", 104, 113, 114, 115);
    public static readonly OverlayMetric GpuUsage = new("gpu_usage", "GPU Usage", "%", 106, 119, 120, 121);
    public static readonly OverlayMetric MemoryUsage = new("mem_usage", "Memory Usage", "%", 109, 128, 129, 130);
    public static readonly OverlayMetric Clock = new("clock", "", "", 110, 131, 132, 0, DateTime: true);

    public static readonly IReadOnlyList<OverlayMetric> All = [CpuUsage, CpuTemperature, GpuUsage, GpuTemperature, MemoryUsage, Clock];
}

/// <summary>
/// Builds the single-area 2240x1080 overlay (at most three metrics) with the geometry of the vendor layout as
/// documented by the community driver, and the per-second MetricBatch updates.
/// </summary>
public static class OverlayBuilder
{
    private const int ScreenWidth = 2240, ScreenHeight = 1080, TextOffsetX = 60, TextOffsetY = -20;
    private const int ValueSize = 160, TitleSize = 30, UnitSize = 36, GroupHeight = 160;
    private const string Font = "roboto-regular";
    public const int MaxMetrics = 3;

    public static OverlayLayout Build(IReadOnlyList<OverlayMetric> metrics, uint textColor, Func<OverlayMetric, (string value, string unit)> initial)
    {
        if (metrics.Count is 0 or > MaxMetrics) throw new ArgumentException($"Choose 1 to {MaxMetrics} metrics.");
        if (metrics.Distinct().Count() != metrics.Count) throw new ArgumentException("Duplicate metric.");
        var layout = new OverlayLayout();
        for (int i = 0; i < metrics.Count; i++)
        {
            var m = metrics[i];
            int y = metrics.Count == 1 ? ScreenHeight / 2 : ScreenHeight / (metrics.Count + 1) * (i + 1) + i * 10;
            y -= ValueSize / 2;
            var group = new OverlayGroup
            {
                GroupId = m.GroupId,
                GroupX = TextOffsetX,
                GroupY = (uint)(y + TextOffsetY),
                GroupWidth = ScreenWidth - TextOffsetX * 2,
                GroupHeight = GroupHeight,
                TextAlign = 1, // left
                LineGap = -10,
            };
            var (value, unit) = initial(m);
            if (m.DateTime)
            {
                group.Labels.Add(Label(m.TitleId, 1, 13, TitleSize, textColor, value));
                group.Labels.Add(Label(m.ValueId, 0, 0, ValueSize, textColor, unit));
            }
            else
            {
                group.Labels.Add(Label(m.TitleId, 1, 13, TitleSize, textColor, m.Title));
                group.Labels.Add(Label(m.ValueId, 0, 0, ValueSize, textColor, value));
                group.Labels.Add(Label(m.UnitId, 0, 0, UnitSize, textColor, unit));
            }
            layout.LabelGroups.Add(group);
        }
        return layout;
    }

    /// <summary>Per-second update. For the clock, "value" is the date (title label) and "unit" the time.</summary>
    public static MetricBatch Update(IReadOnlyList<OverlayMetric> metrics, Func<OverlayMetric, (string value, string unit)> current)
    {
        var batch = new MetricBatch();
        foreach (var m in metrics)
        {
            var (value, unit) = current(m);
            if (m.DateTime)
            {
                batch.LabelGroups.Add(Text(m.GroupId, m.TitleId, value));
                batch.LabelGroups.Add(Text(m.GroupId, m.ValueId, unit));
                continue;
            }
            batch.LabelGroups.Add(Text(m.GroupId, m.ValueId, value));
            if (m.UnitId != 0 && m.Unit == "°C") batch.LabelGroups.Add(Text(m.GroupId, m.UnitId, unit));
        }
        return batch;
    }

    private static OverlayLabel Label(uint id, uint line, int gap, int size, uint color, string text) => new()
    {
        LabelId = id, Line = line, GapLeft = gap, TextFont = Font, TextSize = (uint)size, TextColor = color, Text = text,
    };

    private static OverlayGroupUpdate Text(uint group, uint label, string text) => new()
    {
        GroupId = group,
        LabelTexts = { new OverlayLabelUpdate { LabelId = label, Text = text } },
    };
}
