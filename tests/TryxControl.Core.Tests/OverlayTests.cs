using TryxControl.Core.Device;
using TryxControl.Core.Wire;
using TryxControl.Probe.Logging;

namespace TryxControl.Core.Tests;

public class OverlayTests : IDisposable
{
    private readonly ProbeLog _log = new(Path.Combine(Path.GetTempPath(), "tryx-overlay-test.log"), verboseConsole: false);
    public void Dispose() => _log.Dispose();

    private static (string, string) Values(OverlayMetric m) => m.DateTime ? ("17/12/2026", "11:15") : ("42", m.Unit);

    [Fact]
    public void Layout_UsesVendorIdsAndGeometry()
    {
        var layout = OverlayBuilder.Build([OverlayMetric.CpuUsage, OverlayMetric.GpuTemperature], 0xFFFFFF, Values);
        Assert.Equal(new uint[] { 102, 104 }, layout.LabelGroups.Select(g => g.GroupId));
        var cpu = layout.LabelGroups[0];
        Assert.Equal(60u, cpu.GroupX);
        Assert.Equal(2120u, cpu.GroupWidth);
        Assert.Equal((uint)(1080 / 3 - 80 - 20), cpu.GroupY);
        Assert.Equal(new uint[] { 107, 108, 109 }, cpu.Labels.Select(l => l.LabelId));
        Assert.All(cpu.Labels, l => Assert.Equal("roboto-regular", l.TextFont));
    }

    [Fact]
    public void Layout_RejectsMoreThanThreeOrDuplicates()
    {
        Assert.Throws<ArgumentException>(() => OverlayBuilder.Build(
            [OverlayMetric.CpuUsage, OverlayMetric.GpuUsage, OverlayMetric.MemoryUsage, OverlayMetric.Clock], 0, Values));
        Assert.Throws<ArgumentException>(() => OverlayBuilder.Build([OverlayMetric.CpuUsage, OverlayMetric.CpuUsage], 0, Values));
    }

    [Fact]
    public void MetricBatch_UpdatesValueLabels_AndClockTexts()
    {
        var batch = OverlayBuilder.Update([OverlayMetric.CpuUsage, OverlayMetric.Clock], Values);
        Assert.Equal(new uint[] { 108, 131, 132 }, batch.LabelGroups.Select(g => g.LabelTexts[0].LabelId));
        Assert.Equal("42", batch.LabelGroups[0].LabelTexts[0].Text);
    }

    [Fact]
    public void MetricBatch_IsHeaderless()
    {
        var fake = new FakePanorama();
        var device = TryxDevice.Attach(fake, _log);
        device.SendMetrics(OverlayBuilder.Update([OverlayMetric.CpuUsage], Values));
        Assert.Null(fake.Received[^1].Header);
        Assert.Equal(Request.BodyOneofCase.MetricBatch, fake.Received[^1].BodyCase);
    }

    [Fact]
    public void Session_WithOverlay_SendsLayoutMetricsAndAlternatesLease()
    {
        FakePanorama? fake = null;
        using var session = new TryxSession(_log, () => TryxDevice.Attach(fake = new FakePanorama(), _log), () => Array.Empty<string>());
        session.Start();
        Assert.True(SpinWait.SpinUntil(() => session.State == SessionState.Connected, 3000));
        session.SetOverlayAsync(new TryxSession.OverlayPlan([OverlayMetric.CpuUsage], 0xFFFFFF, Values)).Wait(3000);
        Thread.Sleep(4600);
        var bodies = fake!.Received.ToList();
        Assert.Contains(bodies, r => r.BodyCase == Request.BodyOneofCase.OverlayLayout && r.Header.TrackId != 0);
        Assert.Contains(bodies, r => r.BodyCase == Request.BodyOneofCase.OverlayLayout && r.Header.TrackId == 0);
        Assert.True(bodies.Count(r => r.BodyCase == Request.BodyOneofCase.MetricBatch) >= 4, string.Join(",", bodies.Select(b => b.BodyCase)));
        Assert.Contains(bodies, r => r.BodyCase == Request.BodyOneofCase.Ping);
    }

    [Fact]
    public void Session_RefusedOverlay_IsSwitchedOff_WithoutReconnecting()
    {
        int connections = 0;
        string? rejected = null;
        FakePanorama? fake = null;
        using var session = new TryxSession(_log, () =>
        {
            connections++;
            fake = new FakePanorama
            {
                Override = q => q.BodyCase == Request.BodyOneofCase.MetricBatch
                    ? new Response { Header = new WireHeader { Version = 1 }, Error = new ProtocolError { Code = ProtocolError.Types.Code.UnsupportedBody } }
                    : null,
            };
            return TryxDevice.Attach(fake, _log);
        }, () => Array.Empty<string>());
        session.OverlayRejected += m => rejected = m;
        session.Start();
        Assert.True(SpinWait.SpinUntil(() => session.State == SessionState.Connected, 3000));
        session.SetOverlayAsync(new TryxSession.OverlayPlan([OverlayMetric.CpuUsage], 0xFFFFFF, Values)).Wait(3000);
        Assert.True(SpinWait.SpinUntil(() => rejected is not null, 6000));
        Thread.Sleep(2500);
        Assert.Equal(1, connections);
        Assert.Equal(SessionState.Connected, session.State);
        Assert.True(fake!.Received.Count(r => r.BodyCase == Request.BodyOneofCase.MetricBatch) <= 2);
    }
}
