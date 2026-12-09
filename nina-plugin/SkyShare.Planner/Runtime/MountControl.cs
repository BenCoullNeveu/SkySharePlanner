using System;
using System.Threading;
using System.Threading.Tasks;
using NINA.Astrometry;
using NINA.Core.Model;
using NINA.Equipment.Interfaces.Mediator;

namespace SkyShare.Planner.Runtime {

    /// <summary>
    /// Parks the mount while nothing runs (a wait before a target with no fill, or no
    /// fill after the targets), and gets it back to work for the next target.
    /// </summary>
    public sealed class MountControl {
        private readonly ITelescopeMediator telescope;
        private readonly IGuiderMediator guider;

        public MountControl(ITelescopeMediator telescope, IGuiderMediator guider) {
            this.telescope = telescope;
            this.guider = guider;
        }

        /// <summary>Stops guiding and parks. Returns whether guiding was running (to resume it). Never throws except on cancel.</summary>
        public async Task<bool> Park(string why, IProgress<ApplicationStatus>? progress, CancellationToken token) {
            var wasGuiding = false;
            try {
                var g = guider.GetInfo();
                if (g.Connected) {
                    wasGuiding = true; // StopGuiding is harmless when idle; resuming is what matters
                    progress?.Report(new ApplicationStatus { Status = $"Stopping guiding: {why}" });
                    await guider.StopGuiding(token);
                }
                var scope = telescope.GetInfo();
                if (scope.Connected && !scope.AtPark) {
                    progress?.Report(new ApplicationStatus { Status = $"Parking: {why}" });
                    if (!await telescope.ParkTelescope(progress, token))
                        StatusReporter.Warn("park_failed", $"the mount did not park ({why})");
                }
            } catch (OperationCanceledException) {
                throw;
            } catch (Exception e) {
                StatusReporter.Warn("park_failed", $"could not park ({why}): {e.Message}");
            }
            return wasGuiding;
        }

        /// <summary>
        /// Unparks, slews to the next target and restarts guiding if it was running, so the
        /// target's own Slew and Center finds guiding on and resumes it after centring.
        /// Problems are warnings: the target block's own slew still runs.
        /// </summary>
        public async Task Resume(double raHours, double decDegrees, bool guide, string target,
                                 IProgress<ApplicationStatus>? progress, CancellationToken token) {
            try {
                var scope = telescope.GetInfo();
                if (!scope.Connected) return;
                if (scope.AtPark) {
                    progress?.Report(new ApplicationStatus { Status = $"Unparking for {target}" });
                    if (!await telescope.UnparkTelescope(progress, token)) {
                        StatusReporter.Warn("unpark_failed", $"the mount did not unpark for {target}");
                        return;
                    }
                }
                telescope.SetTrackingEnabled(true);
                progress?.Report(new ApplicationStatus { Status = $"Slewing to {target}" });
                var coords = new Coordinates(Angle.ByHours(raHours), Angle.ByDegree(decDegrees), Epoch.J2000);
                await telescope.SlewToCoordinatesAsync(coords, token);
                if (guide && guider.GetInfo().Connected) {
                    progress?.Report(new ApplicationStatus { Status = $"Starting guiding for {target}" });
                    if (!await guider.StartGuiding(false, progress, token))
                        StatusReporter.Warn("guiding_not_resumed", $"guiding did not start after the park, before {target}");
                }
            } catch (OperationCanceledException) {
                throw;
            } catch (Exception e) {
                StatusReporter.Warn("unpark_failed", $"getting the mount back for {target}: {e.Message}");
            }
        }
    }
}
