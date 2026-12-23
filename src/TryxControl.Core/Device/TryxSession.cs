using System.Collections.Concurrent;
using TryxControl.Core.Wire;
using TryxControl.Probe.Logging;

namespace TryxControl.Core.Device;

public enum SessionState { Disconnected, Connecting, Connected, Blocked }

/// <summary>
/// Owns the device for the application's lifetime: connects, sends the keepalive every 2 s, runs queued
/// operations on its own thread, and reconnects after a USB fault (never while KANALI or a firmware tool runs).
/// </summary>
public sealed class TryxSession : IDisposable
{
    public static readonly TimeSpan KeepaliveInterval = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    /// <summary>
    /// The PANORAMA sometimes reboots in a loop, dropping about 5.6 s after each connection (120 drops logged by
    /// KANALI on 11-14 Dec 2026, before this app existed). After this many short sessions in a row, slow down.
    /// </summary>
    public const int ShortSessionsBeforeSlowdown = 3;

    private readonly TimeSpan _reconnectDelay, _unstableDelay, _stableAfter;
    private int _shortSessions;

    private readonly ProbeLog _log;
    private readonly Func<TryxDevice> _connect;
    private readonly Func<IReadOnlyList<string>> _conflicts;
    private readonly BlockingCollection<Action<TryxDevice>> _work = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _thread;
    private TryxDevice? _device;
    private volatile OverlayPlan? _overlay;

    /// <summary>Overlay to keep on screen: layout + per-second metric source.</summary>
    public sealed record OverlayPlan(IReadOnlyList<OverlayMetric> Metrics, uint TextColor, Func<OverlayMetric, (string value, string unit)> Read);

    public SessionState State { get; private set; } = SessionState.Disconnected;
    public string StatusText { get; private set; } = Lang.T("Déconnecté", "Disconnected");
    public DeviceInformation? Information => _device?.Information;
    public SystemConfiguration? System => _device?.System;

    /// <summary>Raised on the session thread whenever <see cref="State"/> or <see cref="StatusText"/> changes.</summary>
    public event Action? StateChanged;
    /// <summary>Raised on the session thread after each successful (re)connection.</summary>
    public event Action<TryxDevice>? Connected;
    /// <summary>Raised on the session thread when the display refuses the overlay (it is then switched off).</summary>
    public event Action<string>? OverlayRejected;

    public TryxSession(ProbeLog log, Func<TryxDevice>? connect = null, Func<IReadOnlyList<string>>? conflicts = null,
        TimeSpan? reconnectDelay = null, TimeSpan? unstableDelay = null, TimeSpan? stableAfter = null)
    {
        _reconnectDelay = reconnectDelay ?? ReconnectDelay;
        _unstableDelay = unstableDelay ?? TimeSpan.FromSeconds(60);
        _stableAfter = stableAfter ?? TimeSpan.FromSeconds(30);
        _log = log;
        _connect = connect ?? (() => TryxDevice.Connect(log));
        _conflicts = conflicts ?? (() => DeviceGuard.ConflictingProcesses().Select(p => p.Name).Distinct().ToList());
        _thread = new Thread(Loop) { IsBackground = true, Name = "TRYX session" };
    }

    public bool IsUnstable => _shortSessions >= ShortSessionsBeforeSlowdown;

    public void Start() => _thread.Start();

    /// <summary>Queues an operation; the task completes with its result or exception.</summary>
    public Task<T> RunAsync<T>(Func<TryxDevice, T> operation)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (State != SessionState.Connected)
        {
            tcs.SetException(new InvalidOperationException(Lang.T("L'écran n'est pas connecté.", "The display is not connected.")));
            return tcs.Task;
        }
        _work.Add(device =>
        {
            try { tcs.SetResult(operation(device)); }
            catch (Exception ex) { tcs.SetException(ex); throw; }
        });
        return tcs.Task;
    }

    private void Loop()
    {
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            var conflicts = _conflicts();
            if (conflicts.Count > 0)
            {
                SetState(SessionState.Blocked, Lang.T($"En attente : fermer {string.Join(", ", conflicts)}", $"Waiting: close {string.Join(", ", conflicts)}"));
                if (token.WaitHandle.WaitOne(ReconnectDelay)) break;
                continue;
            }

            SetState(SessionState.Connecting, Lang.T("Connexion…", "Connecting…"));
            try
            {
                _device = _connect();
            }
            catch (Exception ex)
            {
                _log.Warn($"Connection failed: {ex.Message}");
                SetState(SessionState.Disconnected, ex.Message);
                if (token.WaitHandle.WaitOne(ReconnectDelay)) break;
                continue;
            }

            SetState(SessionState.Connected, Lang.T($"Connecté — {_device.Information.ProductName} {_device.Information.FirmwareVersion}", $"Connected: {_device.Information.ProductName} {_device.Information.FirmwareVersion}"));
            var connectedAt = Environment.TickCount64;
            try
            {
                Connected?.Invoke(_device);
                Serve(_device, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _log.Info("Session stopped.");
            }
            catch (Exception ex)
            {
                bool stable = Environment.TickCount64 - connectedAt >= _stableAfter.TotalMilliseconds;
                _shortSessions = stable ? 0 : _shortSessions + 1;
                _log.Error($"Session ended (short sessions in a row: {_shortSessions}): {ex.Message}");
                SetState(SessionState.Disconnected, IsUnstable
                    ? Lang.T($"L'écran redémarre en boucle — nouvel essai dans {_unstableDelay.TotalSeconds:0} s", $"The display keeps restarting; next try in {_unstableDelay.TotalSeconds:0} s")
                    : Lang.T("Connexion perdue — reconnexion…", "Connection lost, reconnecting…"));
            }
            finally
            {
                var device = _device;
                _device = null;
                device?.Dispose();
                FailQueued();
            }
            if (!token.IsCancellationRequested) token.WaitHandle.WaitOne(IsUnstable ? _unstableDelay : _reconnectDelay);
        }
        SetState(SessionState.Disconnected, Lang.T("Arrêté", "Stopped"));
    }

    /// <summary>Shows (or, with null, removes) the metric overlay. Applied on the session thread.</summary>
    public Task SetOverlayAsync(OverlayPlan? plan) => RunAsync(device =>
    {
        _overlay = plan;
        _activeLayout = plan is null ? new Wire.OverlayLayout() : OverlayBuilder.Build(plan.Metrics, plan.TextColor, plan.Read);
        device.SetOverlay(_activeLayout);
        return true;
    });

    private Wire.OverlayLayout? _activeLayout;

    private void Serve(TryxDevice device, CancellationToken token)
    {
        // After a reconnection, the overlay chosen earlier is shown again.
        if (_overlay is { } plan)
        {
            _activeLayout = OverlayBuilder.Build(plan.Metrics, plan.TextColor, plan.Read);
            device.SetOverlay(_activeLayout);
        }
        var nextPing = DateTime.UtcNow;
        var nextMetrics = DateTime.UtcNow;
        bool leaseTurn = false;
        while (true)
        {
            var now = DateTime.UtcNow;
            var next = _overlay is null ? nextPing : (nextPing < nextMetrics ? nextPing : nextMetrics);
            int wait = (int)Math.Clamp((next - now).TotalMilliseconds, 0, 2000);
            if (_work.TryTake(out var job, wait, token))
            {
                job(device); // any failure ends the session; it reconnects and bootstraps again
                continue;
            }
            now = DateTime.UtcNow;
            try
            {
                if (_overlay is { } current && now >= nextMetrics)
                {
                    device.SendMetrics(OverlayBuilder.Update(current.Metrics, current.Read));
                    nextMetrics = now + TimeSpan.FromSeconds(1);
                }
                if (now >= nextPing)
                {
                    // As the vendor app: with an overlay shown, alternate Ping and the overlay "lease".
                    if (_overlay is not null && leaseTurn && _activeLayout is not null) device.RefreshOverlayLease(_activeLayout);
                    else device.Ping();
                    leaseTurn = !leaseTurn;
                    nextPing = now + KeepaliveInterval;
                }
            }
            catch (TryxProtocolException ex) when (_overlay is not null && ex.Message.StartsWith("Device returned", StringComparison.Ordinal))
            {
                // The display refused an overlay frame: stop the overlay instead of reconnecting in a loop.
                _log.Error($"Overlay refused by the display, overlay disabled: {ex.Message}");
                _overlay = null;
                device.SetOverlay(new Wire.OverlayLayout());
                device.DiscardQueuedReplies(1200);
                OverlayRejected?.Invoke(ex.Message);
                nextPing = DateTime.UtcNow + KeepaliveInterval;
            }
        }
    }

    private void FailQueued()
    {
        while (_work.TryTake(out var job))
        {
            try { job(null!); } catch { /* the job's task receives the exception (device gone) */ }
        }
    }

    private void SetState(SessionState state, string text)
    {
        State = state;
        StatusText = text;
        StateChanged?.Invoke();
    }

    public void Dispose()
    {
        _stop.Cancel();
        if (_thread.IsAlive) _thread.Join(TimeSpan.FromSeconds(5));
        _work.Dispose();
        _stop.Dispose();
    }
}
