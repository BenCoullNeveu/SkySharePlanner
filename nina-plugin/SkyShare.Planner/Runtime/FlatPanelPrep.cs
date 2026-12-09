using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NINA.Core.Model;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;

namespace SkyShare.Planner.Runtime {

    /// <summary>What one flat panel step does (see the SkyShare: Flat Panel instruction).</summary>
    public enum FlatPanelAction { PowerOn, Connect, CloseCover, Disconnect, PowerOff }

    /// <summary>
    /// The flat panel steps around calibration frames. Before the calibration sequence the
    /// panel is normally off and disconnected, so (per the plugin options) the session
    /// powers it up on its switch port, connects it in NINA, closes the cover, then
    /// disconnects it and cuts its power. Each step is its own instruction in the
    /// sequence, so NINA shows which one is running, done or failed.
    /// </summary>
    public static class FlatPanelPrep {
        private static readonly TimeSpan ConnectFor = TimeSpan.FromSeconds(90), RetryEvery = TimeSpan.FromSeconds(10);

        /// <summary>Port names of the connected switch, in NINA's order (empty when no switch is connected).</summary>
        public static IReadOnlyList<string> SwitchPorts(ISwitchMediator switches) {
            var info = switches.GetInfo();
            return info is { Connected: true, WritableSwitches: { } w } ? w.Select(s => s.Name).ToList() : Array.Empty<string>();
        }

        /// <summary>The steps tonight's calibration sequence starts with, from the plugin options.</summary>
        public static IReadOnlyList<FlatPanelAction> Steps(SkyShareOptions o) {
            var port = !string.IsNullOrWhiteSpace(o.FlatPanelSwitch);
            var steps = new List<FlatPanelAction>();
            if (o.ConnectFlatPanelForCalibration) {
                if (port) steps.Add(FlatPanelAction.PowerOn);
                steps.Add(FlatPanelAction.Connect);
            }
            steps.Add(FlatPanelAction.CloseCover);
            if (o.DisconnectFlatPanelWhenClosed) {
                steps.Add(FlatPanelAction.Disconnect);
                if (port) steps.Add(FlatPanelAction.PowerOff);
            }
            return steps;
        }

        /// <summary>Instruction title for a step, e.g. "Power the flat panel off (Panel)".</summary>
        public static string Title(FlatPanelAction a, string port) {
            var p = string.IsNullOrWhiteSpace(port) ? "" : $" ({port.Trim()})";
            return a switch {
                FlatPanelAction.PowerOn => "Power the flat panel on" + p,
                FlatPanelAction.Connect => "Connect the flat panel in NINA",
                FlatPanelAction.CloseCover => "Close the flat panel cover",
                FlatPanelAction.Disconnect => "Disconnect the flat panel from NINA",
                FlatPanelAction.PowerOff => "Cut power to the flat panel" + p,
                _ => a.ToString(),
            };
        }

        /// <summary>Few-word label for summaries: "power on", "connect", "close", "disconnect", "power off".</summary>
        public static string Short(FlatPanelAction a) => a switch {
            FlatPanelAction.PowerOn => "power on",
            FlatPanelAction.Connect => "connect",
            FlatPanelAction.CloseCover => "close",
            FlatPanelAction.Disconnect => "disconnect",
            FlatPanelAction.PowerOff => "power off",
            _ => a.ToString(),
        };

        /// <summary>
        /// Runs one step and returns what happened. Throws when the step failed; the
        /// instruction decides whether that stops the darks.
        /// </summary>
        public static async Task<string> Run(FlatPanelAction action, ISwitchMediator switches, IFlatDeviceMediator flat,
                                             SkyShareOptions o, IProgress<ApplicationStatus>? progress, CancellationToken token) {
            var port = o.FlatPanelSwitch.Trim();
            switch (action) {
                case FlatPanelAction.PowerOn:
                    if (port.Length == 0) return "no switch port set in the plugin options: nothing to power on";
                    return await SetPower(switches, port, on: true, progress, token)
                        ? $"flat panel powered on ({port})" : $"flat panel was already powered ({port})";

                case FlatPanelAction.Connect:
                    if (flat.GetInfo().Connected) return "flat panel was already connected";
                    await Connect(flat, token);
                    return "flat panel connected in NINA";

                case FlatPanelAction.CloseCover: {
                    var info = flat.GetInfo();
                    if (!info.Connected)
                        throw new Exception("the flat panel is not connected, so its cover can't be closed " +
                                            "(turn on 'Connect flat panel before calibration' in the plugin options, or connect it earlier)");
                    if (!info.SupportsOpenClose) {
                        StatusReporter.Warn("flat_cover_unsupported", "the flat panel has no cover to close; make sure the scope is covered for the darks.");
                        return "flat panel has no cover: make sure the scope is covered";
                    }
                    if (info.CoverState == CoverState.Closed) return "flat panel cover was already closed";
                    await flat.CloseCover(progress, token);
                    var state = flat.GetInfo().CoverState;
                    if (state != CoverState.Closed)
                        throw new Exception($"the flat panel cover did not close (it reports {state})");
                    return "flat panel cover closed";
                }

                case FlatPanelAction.Disconnect:
                    if (!flat.GetInfo().Connected) return "flat panel was already disconnected";
                    await flat.Disconnect();
                    if (flat.GetInfo().Connected) throw new Exception("the flat panel is still connected in NINA");
                    return "flat panel disconnected from NINA";

                case FlatPanelAction.PowerOff:
                    if (port.Length == 0) return "no switch port set in the plugin options: power left on";
                    if (flat.GetInfo().Connected) await flat.Disconnect(); // never pull power from a connected device
                    return await SetPower(switches, port, on: false, progress, token)
                        ? $"flat panel power cut ({port})" : $"flat panel power was already off ({port})";

                default:
                    throw new ArgumentOutOfRangeException(nameof(action));
            }
        }

        /// <summary>
        /// Runs all of tonight's steps in a row (SkyShare Fill, which doesn't add them as
        /// instructions), reporting each one. Throws if powering on, connecting or closing
        /// fails; a failed disconnect or power cut is a warning.
        /// </summary>
        public static async Task RunAll(ISwitchMediator switches, IFlatDeviceMediator flat, SkyShareOptions o,
                                        IProgress<ApplicationStatus>? progress, CancellationToken token) {
            foreach (var a in Steps(o)) {
                progress?.Report(new ApplicationStatus { Status = Title(a, o.FlatPanelSwitch) });
                try {
                    StatusReporter.Report("flat_panel_" + Short(a).Replace(' ', '_'), await Run(a, switches, flat, o, progress, token));
                } catch (Exception e) when (e is not OperationCanceledException && a is FlatPanelAction.Disconnect or FlatPanelAction.PowerOff) {
                    StatusReporter.Warn("flat_panel_" + Short(a).Replace(' ', '_') + "_failed", $"{Title(a, o.FlatPanelSwitch)}: {e.Message}");
                }
            }
        }

        /// <summary>Sets the panel's switch port to its maximum (on) or minimum (off). False when it already was.</summary>
        private static async Task<bool> SetPower(ISwitchMediator switches, string port, bool on,
                                                 IProgress<ApplicationStatus>? progress, CancellationToken token) {
            var what = on ? "turned on" : "turned off";
            if (!switches.GetInfo().Connected && !await switches.Connect())
                throw new Exception($"the switch is not connected, so the flat panel port '{port}' can't be {what}");
            var writable = switches.GetInfo().WritableSwitches?.ToList() ?? new();
            var index = writable.FindIndex(s => string.Equals(s.Name, port, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                throw new Exception($"the switch has no port named '{port}' (ports: {string.Join(", ", writable.Select(s => s.Name))})");
            var sw = writable[index];
            var target = on ? sw.Maximum : sw.Minimum;
            if (on ? sw.Value >= sw.Maximum : sw.Value <= sw.Minimum) return false;
            await switches.SetSwitchValue((short)index, target, progress, token);
            if (on) await Task.Delay(TimeSpan.FromSeconds(5), token); // let the panel start before NINA talks to it
            return true;
        }

        /// <summary>A freshly powered panel can take a while to answer: retry for up to 90 s.</summary>
        private static async Task Connect(IFlatDeviceMediator flat, CancellationToken token) {
            var until = DateTime.Now + ConnectFor;
            while (true) {
                try {
                    if (await flat.Connect() || flat.GetInfo().Connected) return;
                } catch (Exception) when (DateTime.Now < until) { /* still starting */ }
                if (DateTime.Now >= until)
                    throw new Exception("could not connect the flat panel within 90 s (is it selected in the NINA profile and powered?)");
                await Task.Delay(RetryEvery, token);
            }
        }
    }
}
