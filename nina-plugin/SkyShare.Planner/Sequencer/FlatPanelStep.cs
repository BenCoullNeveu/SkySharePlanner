using System;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using NINA.Core.Model;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.Utility;
using SkyShare.Planner.Runtime;

namespace SkyShare.Planner.Sequencer {

    /// <summary>
    /// One flat panel step: power on, connect, close the cover, disconnect, or cut power.
    /// SkyShareAstro Session puts the steps the plugin options ask for at the top of the
    /// calibration sequence, so each one shows in the sequencer as it runs. If powering
    /// on, connecting or closing fails, the darks are skipped (taken with the cover open
    /// they would be useless); a failed disconnect or power cut is only a warning.
    /// It can also be added by hand, e.g. to cut the panel's power at the end of a night.
    /// </summary>
    [ExportMetadata("Name", "SkyShare: Flat Panel")]
    [ExportMetadata("Description", "Powers the flat panel on or off on its switch port, connects or disconnects it in NINA, or closes its cover.")]
    [ExportMetadata("Icon", "SkyShareLogoSVG")]
    [ExportMetadata("Category", "SkyShare")]
    [Export(typeof(ISequenceItem))]
    [JsonObject(MemberSerialization.OptIn)]
    public class FlatPanelStep : SequenceItem {
        private readonly IProfileService profileService;
        private readonly ISwitchMediator switches;
        private readonly IFlatDeviceMediator flat;

        [ImportingConstructor]
        public FlatPanelStep(IProfileService profileService, ISwitchMediator switchMediator, IFlatDeviceMediator flatDeviceMediator) {
            this.profileService = profileService;
            switches = switchMediator;
            flat = flatDeviceMediator;
        }

        private FlatPanelStep(FlatPanelStep copyMe) : this(copyMe.profileService, copyMe.switches, copyMe.flat) {
            CopyMetaData(copyMe);
            Action = copyMe.Action;
        }

        /// <summary>A generated step for the calibration sequence, named after what it does.</summary>
        public static FlatPanelStep Generated(IProfileService profileService, ISwitchMediator switches,
                                              IFlatDeviceMediator flat, FlatPanelAction action) {
            var step = new FlatPanelStep(profileService, switches, flat) { Action = action };
            step.Name = SequenceTree.GeneratedPrefix + step.Title;
            step.ErrorBehavior = StopsDarks(action) ? InstructionErrorBehavior.SkipInstructionSetOnError
                                                    : InstructionErrorBehavior.ContinueOnError;
            step.Attempts = 1;
            return step;
        }

        /// <summary>Steps that must succeed before darks: without them the cover may be open.</summary>
        private static bool StopsDarks(FlatPanelAction a) =>
            a is FlatPanelAction.PowerOn or FlatPanelAction.Connect or FlatPanelAction.CloseCover;

        public static FlatPanelAction[] Actions { get; } = (FlatPanelAction[])Enum.GetValues(typeof(FlatPanelAction));

        private FlatPanelAction action = FlatPanelAction.CloseCover;
        [JsonProperty]
        public FlatPanelAction Action {
            get => action;
            set { action = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(Title)); }
        }

        /// <summary>What the step does, in words (shown on the instruction).</summary>
        public string Title => FlatPanelPrep.Title(Action, SkyShareOptions.Get(profileService).FlatPanelSwitch);

        private string lastResult = "";
        public string LastResult { get => lastResult; private set { lastResult = value; RaisePropertyChanged(); } }

        public override async Task Execute(IProgress<ApplicationStatus> progress, CancellationToken token) {
            progress?.Report(new ApplicationStatus { Status = Title });
            try {
                var result = await FlatPanelPrep.Run(Action, switches, flat, SkyShareOptions.Get(profileService), progress, token);
                LastResult = Capitalize(result);
                StatusReporter.Report("flat_panel_" + FlatPanelPrep.Short(Action).Replace(' ', '_'), result, new { action = Action.ToString() });
            } catch (OperationCanceledException) {
                throw;
            } catch (Exception e) {
                LastResult = "Failed: " + e.Message;
                if (StopsDarks(Action) && PlanStore.Plan is not null && PlanStore.IsCalibrationNight) {
                    StatusReporter.Error("calibration_cover_failed", $"calibration stopped before the darks: {e.Message}");
                } else {
                    StatusReporter.Warn("flat_panel_" + FlatPanelPrep.Short(Action).Replace(' ', '_') + "_failed", $"{Title}: {e.Message}");
                }
                throw new SequenceEntityFailedException(e.Message);
            }
        }

        private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

        public override object Clone() => new FlatPanelStep(this);

        public override string ToString() => $"Category: {Category}, Item: {nameof(FlatPanelStep)}, Action: {Action}";
    }
}
