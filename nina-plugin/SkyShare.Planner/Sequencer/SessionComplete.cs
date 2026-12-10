using System;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Profile.Interfaces;
using NINA.Sequencer.SequenceItem;
using SkyShare.Planner.Core;
using SkyShare.Planner.Runtime;

namespace SkyShare.Planner.Sequencer {

    /// <summary>
    /// Last instruction of the night (End area, after SkyShare Flats).
    /// Writes "&lt;night&gt;_&lt;client&gt;.session.json" next to the plan: what was
    /// captured, and the actions the compute server should run once the files
    /// have arrived through Dropbox. SkyStack's session watcher does the rest.
    ///
    /// Then (plugin option "Preview the next night at session end") posts a brief
    /// preview of the next night: its SkyShare plan if one is already in the plans
    /// folder, otherwise what Target Scheduler would run. This also runs on nights
    /// without a SkyShare plan.
    ///
    /// Never fails the sequence: if something goes wrong it logs and reports.
    /// </summary>
    [ExportMetadata("Name", "SkyShare: Session Complete")]
    [ExportMetadata("Description", "Writes the session manifest that tells SkyStack to process tonight's data, then previews the next night.")]
    [ExportMetadata("Icon", "CheckedCircledSVG")]  // VERIFY icon key
    [ExportMetadata("Category", "SkyShare")]
    [Export(typeof(ISequenceItem))]
    [JsonObject(MemberSerialization.OptIn)]
    public class SessionComplete : SequenceItem {
        private readonly IProfileService profileService;

        [ImportingConstructor]
        public SessionComplete(IProfileService profileService) {
            this.profileService = profileService;
        }

        private SessionComplete(SessionComplete copyMe) : this(copyMe.profileService) { CopyMetaData(copyMe); }

        private string lastManifest = "";
        public string LastManifest { get => lastManifest; private set { lastManifest = value; RaisePropertyChanged(); } }

        private string nextNight = "";
        /// <summary>Result of the next-night preview, shown under the instruction.</summary>
        public string NextNight { get => nextNight; private set { nextNight = value; RaisePropertyChanged(); } }

        public override async Task Execute(IProgress<ApplicationStatus> progress, CancellationToken token) {
            WriteManifest();

            var o = SkyShareOptions.Get(profileService);
            if (o.SendNextNightPreview) {
                progress?.Report(new ApplicationStatus { Status = "Previewing the next night" });
                NextNight = await NextNightPreview.Publish(profileService, o);
            }
        }

        private void WriteManifest() {
            var plan = PlanStore.Plan;
            var planPath = PlanStore.PlanPath;
            if (plan is null || planPath is null) {
                StatusReporter.Warn("session_no_plan", "Session Complete: no plan loaded, no manifest written.");
                return;
            }

            PlanStore.SaveNow(); // final counts, in case NINA restarts and runs the night again
            try {
                var (flatSets, flatsSkipped) = PlanStore.FlatResults();
                var manifest = SessionManifestBuilder.Build(
                    plan, Path.GetFileName(planPath), PlanStore.LightCounts(),
                    flatSets, flatsSkipped, DateTime.UtcNow, PlanStore.DarkResults(),
                    PlanStore.FillResults());

                var dir = Path.GetDirectoryName(planPath)!;
                var final = Path.Combine(dir, SessionManifestBuilder.ManifestFileName(Path.GetFileName(planPath)));
                var tmp = Path.Combine(dir, "." + Path.GetFileName(final) + ".tmp");
                File.WriteAllText(tmp, manifest.ToJson());
                File.Move(tmp, final, overwrite: true);   // atomic on NTFS: the watcher never sees half a file

                LastManifest = Path.GetFileName(final);
                var captured = string.Join(", ", manifest.Targets.Where(t => t.Ran).Select(t => $"{t.Name} ({t.LightsTotal})"));
                StatusReporter.Report("session_complete",
                    $"{manifest.Outcome}: {(captured.Length > 0 ? captured : "no lights")}; " +
                    $"{manifest.Flats.FramesTotal} flats; {manifest.Darks.FramesTotal} darks; " +
                    (manifest.Fill.Mode == FillPlanner.None ? "" : $"fill {manifest.Fill.Mode.Replace('_', ' ')} " +
                        (manifest.Fill.Ran ? $"ran ({manifest.Fill.FramesTotal} frames)" : "did not run") + "; ") +
                    $"{manifest.Actions.Count} job(s) for SkyStack",
                    new { manifest = LastManifest, manifest.Outcome, actions = manifest.Actions.Count });
            } catch (Exception e) {
                Logger.Error($"[SkyShare] Session Complete failed: {e}"); // full stack trace
                StatusReporter.Error("session_manifest_failed", $"could not write the session manifest, so SkyStack won't start: {e.Message}");
            }
        }

        public override object Clone() => new SessionComplete(this);

        public override string ToString() => $"Category: {Category}, Item: {nameof(SessionComplete)}";
    }
}
