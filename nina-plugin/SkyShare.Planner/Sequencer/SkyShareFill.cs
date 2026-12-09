using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using NINA.Astrometry.Interfaces;
using NINA.Core.Model;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using NINA.Sequencer.Conditions;
using NINA.Sequencer.Container;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.SequenceItem.Imaging;
using NINA.Sequencer.Trigger;
using NINA.WPF.Base.Interfaces.Mediator;
using NINA.WPF.Base.Interfaces.ViewModel;
using SkyShare.Planner.Core;
using SkyShare.Planner.Runtime;

namespace SkyShare.Planner.Sequencer {

    /// <summary>
    /// Fills the time left after the last target, as the plan's "fill" section says.
    /// (A Target Scheduler fill also runs in the waits before targets: SkyShare Targets
    /// copies what's inside this container into a "▶ Wait / fill" step before each target.)
    /// Put it inside "When Safe", right after SkyShare Targets, and put your Target
    /// Scheduler container inside it.
    ///
    ///   none             - skipped (the Target Scheduler inside does not run); parks the mount
    ///   target_scheduler - runs what's inside (your Target Scheduler container), if at least
    ///                      MinFillMinutes are left before dawn; otherwise parks the mount.
    ///                      TS frames never belong to a client and get no SkyStack job.
    ///   darks / bias     - stops guiding, parks the mount, closes the flat panel
    ///                      (Calibration nights options), then takes rounds of the fill
    ///                      sets until `until`. The Target Scheduler inside is set aside
    ///                      for the night, as SkyShareAstro Session does on calibration nights.
    ///
    /// The set-aside items are only kept in memory: don't save the sequence as a template
    /// while a darks/bias fill plan is loaded.
    /// </summary>
    [ExportMetadata("Name", "SkyShare Fill")]
    [ExportMetadata("Description", "After the targets: runs the Target Scheduler inside it, or takes dark/bias frames until dawn, as tonight's plan says.")]
    [ExportMetadata("Icon", "SkyShareLogoSVG")]
    [ExportMetadata("Category", "SkyShare")]
    [Export(typeof(ISequenceItem))]       // the instruction list only shows ISequenceItem exports
    [Export(typeof(ISequenceContainer))]
    [JsonObject(MemberSerialization.OptIn)]
    public class SkyShareFill : SequentialContainer {
        private readonly DarksBuilder builder;
        private readonly IProfileService profileService;
        private readonly ISwitchMediator switches;
        private readonly IFlatDeviceMediator flat;
        private readonly ITelescopeMediator telescope;
        private readonly IGuiderMediator guider;
        private string? builtForPlan;
        /// <summary>The template's own items (Target Scheduler), set aside while a darks/bias fill is loaded.</summary>
        private List<ISequenceItem>? setAside;

        [ImportingConstructor]
        public SkyShareFill(
            IProfileService profileService, ICameraMediator cameraMediator, IImagingMediator imagingMediator,
            IImageSaveMediator imageSaveMediator, IImageHistoryVM imageHistoryVM, INighttimeCalculator nighttimeCalculator,
            ISwitchMediator switchMediator, IFlatDeviceMediator flatDeviceMediator,
            ITelescopeMediator telescopeMediator, IGuiderMediator guiderMediator)
            : this(new DarksBuilder(profileService, cameraMediator, imagingMediator, imageSaveMediator,
                imageHistoryVM, nighttimeCalculator), profileService, switchMediator, flatDeviceMediator,
                telescopeMediator, guiderMediator) {
        }

        private SkyShareFill(DarksBuilder builder, IProfileService profileService, ISwitchMediator switches,
                             IFlatDeviceMediator flat, ITelescopeMediator telescope, IGuiderMediator guider) : base() {
            this.builder = builder;
            this.profileService = profileService;
            this.switches = switches;
            this.flat = flat;
            this.telescope = telescope;
            this.guider = guider;
        }

        private string mode = "";
        /// <summary>Shown under the container: what it will run tonight.</summary>
        public string Mode { get => mode; private set { mode = value; RaisePropertyChanged(); } }

        /// <summary>Builds the fill for the loaded plan, once per plan load. Load Plan calls it first; Execute is the fallback.</summary>
        public async Task EnsureBuilt() {
            var plan = PlanStore.Require();
            var key = $"{PlanStore.PlanPath}|{PlanStore.LoadedAt:o}";
            if (builtForPlan == key) return;
            var fill = plan.Fill;
            try {
                await SequenceTree.OnUiThread(() => {
                    SequenceTree.RemoveGenerated(this);
                    if (FillPlanner.TakesFrames(fill)) {
                        if (setAside is null) {
                            setAside = Items.ToList();
                            foreach (var item in setAside) Remove(item);
                        }
                        var created = new List<(int, TakeManyExposures)>();
                        var label = fill.Mode == FillPlanner.Bias ? "FILL BIAS" : "FILL DARKS";
                        var prefix = fill.Mode == FillPlanner.Bias ? "Bias" : "Dark";
                        foreach (var item in builder.Build(FillPlanner.AsDarks(fill), created, FillPlanner.ImageType(fill),
                                                           label, s => $"{prefix} {FillPlanner.Label(fill, s)} per round"))
                            Add(item);
                        PlanStore.SetFill(created);
                    } else {
                        Restore();
                        PlanStore.SetFill(Array.Empty<(int, TakeManyExposures)>());
                    }
                });
            } catch (Exception e) {
                StatusReporter.Error("fill_build_failed", $"could not build the fill: {e.Message}");
                throw;
            }
            builtForPlan = key;
            Mode = fill.Mode switch {
                FillPlanner.None => "No fill tonight: skipped",
                FillPlanner.TargetScheduler => Items.Count == 0
                    ? "Target Scheduler fill, but this container is empty: put your Target Scheduler container inside"
                    : "Target Scheduler fill: runs the containers inside after the targets (no client)",
                _ => FillPlanner.Describe(fill) + " (parks and closes the panel first)",
            };
        }

        /// <summary>Puts the template's own items back.</summary>
        private void Restore() {
            if (setAside is null) return;
            foreach (var item in setAside) Add(item);
            setAside = null;
        }

        /// <summary>The template's own items (your Target Scheduler container), even while set aside: copied into the gaps before targets.</summary>
        public IReadOnlyList<ISequenceItem> TemplateItems() => setAside ?? OwnItems();

        /// <summary>The template's own items, not the generated ▶ blocks.</summary>
        private List<ISequenceItem> OwnItems() =>
            Items.Where(i => i.Name?.StartsWith(SequenceTree.GeneratedPrefix) != true).ToList();

        public override async Task Execute(IProgress<ApplicationStatus> progress, CancellationToken token) {
            if (PlanStore.Plan is null) {
                // Never run the Target Scheduler inside unless a plan asks for it.
                StatusReporter.Report("fill_skipped", "no plan loaded");
                return;
            }
            await EnsureBuilt();
            var fill = PlanStore.Plan.Fill;

            switch (fill.Mode) {
                case FillPlanner.None:
                    StatusReporter.Report("fill_skipped", "no fill in the plan; parking");
                    await new MountControl(telescope, guider).Park("no fill after the targets", progress, token);
                    return;

                case FillPlanner.TargetScheduler:
                    if (OwnItems().Count == 0) {
                        StatusReporter.Warn("fill_empty", "the plan asks for a Target Scheduler fill but SkyShare Fill is empty; " +
                                                          "put your Target Scheduler container inside it");
                        return;
                    }
                    if (TooShortForScheduler() is { } reason) {
                        StatusReporter.Report("fill_skipped", $"Target Scheduler fill skipped: {reason}");
                        await new MountControl(telescope, guider).Park("no time for a fill after the targets", progress, token);
                        return;
                    }
                    PlanStore.FillRan = true;
                    StatusReporter.Report("fill_started", FillPlanner.Describe(fill));
                    await base.Execute(progress, token);
                    StatusReporter.Report("fill_done", "Target Scheduler fill finished");
                    return;

                default: // darks / bias
                    if (UntilPassed()) {
                        StatusReporter.Report("fill_skipped", $"already past {DarkPlanner.UntilLabel(fill.Until)}: no {fill.Mode} fill");
                        return;
                    }
                    StatusReporter.Report("fill_started", FillPlanner.Describe(fill));
                    try {
                        await CoverScope(progress, token);
                    } catch (OperationCanceledException) {
                        throw;
                    } catch (Exception e) {
                        // Frames with the cover open are useless; the rest of the night still runs.
                        StatusReporter.Error("fill_cover_failed", $"{fill.Mode} fill skipped: {e.Message}");
                        return;
                    }
                    PlanStore.FillRan = true;
                    await base.Execute(progress, token);
                    StatusReporter.Report("fill_done",
                        $"{PlanStore.FillResults().Sets.Sum(s => s.FramesTaken)} {fill.Mode} frame(s) taken");
                    return;
            }
        }

        /// <summary>Why there's no time for a Target Scheduler fill before dawn (under MinFillMinutes); null when there is.</summary>
        private string? TooShortForScheduler() {
            try {
                var astro = profileService.ActiveProfile.AstrometrySettings;
                var site = new Site(astro.Latitude, astro.Longitude);
                var night = DateOnly.ParseExact(PlanStore.Plan!.Night, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                var dawn = NightEstimator.Twilight(night, site, TimeZoneInfo.Local).Dawn;
                return FillEstimator.AfterTargetsTooShort(DateTime.Now, dawn, SkyShareOptions.Get(profileService).EstimateSettings);
            } catch (Exception e) {
                NINA.Core.Utility.Logger.Warning($"[SkyShare] fill: could not check the time left before dawn: {e.Message}");
                return null; // let TS decide
            }
        }

        /// <summary>True when the rounds' time condition already says stop (dawn / HH:MM is past).</summary>
        private bool UntilPassed() {
            try {
                var until = SequenceTree.Descendants<ISequenceContainer>(this).Prepend(this)
                    .SelectMany(SequenceTree.Conditions).OfType<TimeCondition>().FirstOrDefault();
                return until is not null && !until.Check(null, null);
            } catch {
                return false; // let the condition decide while running
            }
        }

        /// <summary>Stop guiding, park, close the flat panel: the same panel steps as a calibration night.</summary>
        private async Task CoverScope(IProgress<ApplicationStatus> progress, CancellationToken token) {
            void Status(string s) => progress?.Report(new ApplicationStatus { Status = s });

            if (guider.GetInfo().Connected) {
                Status("Stopping guiding for the fill");
                await guider.StopGuiding(token);
            }
            var scope = telescope.GetInfo();
            if (scope.Connected && !scope.AtPark) {
                Status("Parking the mount for the fill");
                if (!await telescope.ParkTelescope(progress, token))
                    throw new Exception("the mount did not park");
            }
            await FlatPanelPrep.RunAll(switches, flat, SkyShareOptions.Get(profileService), progress, token);
        }

        public override object Clone() {
            // A clone is a fresh template copy: the original items, never the generated ones.
            var source = setAside ?? OwnItems();
            var clone = new SkyShareFill(builder, profileService, switches, flat, telescope, guider) {
                Items = new ObservableCollection<ISequenceItem>(source.Select(i => (ISequenceItem)i.Clone())),
                Conditions = new ObservableCollection<ISequenceCondition>(Conditions.Select(c => (ISequenceCondition)c.Clone())),
                Triggers = new ObservableCollection<ISequenceTrigger>(Triggers.Select(t => (ISequenceTrigger)t.Clone())),
            };
            clone.CopyMetaData(this);
            foreach (var i in clone.Items) i.AttachNewParent(clone);
            foreach (var c in clone.Conditions) c.AttachNewParent(clone);
            foreach (var t in clone.Triggers) t.AttachNewParent(clone);
            return clone;
        }

        public override string ToString() => $"Category: {Category}, Container: {nameof(SkyShareFill)}";
    }
}
