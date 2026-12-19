using NINA.Core.Enum;
using NINA.Core.Utility;
using NINA.Equipment.Interfaces.ViewModel;
using NINA.ObservatoryPlanner.Core;
using NINA.ObservatoryPlanner.Nina;
using NINA.ObservatoryPlanner.UI.Dialogs;
using NINA.Profile.Interfaces;
using NINA.WPF.Base.ViewModel;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace NINA.ObservatoryPlanner.UI {

    /// <summary>One instruction in a stage box: number, category, name and a summary of its settings.</summary>
    public sealed record StageLine(int Number, string Category, string Name, string Summary, bool Disabled = false) {
        public string SummaryText => (Disabled ? "  · disabled" : "") + (string.IsNullOrEmpty(Summary) ? "" : "  · " + Summary);
    }

    /// <summary>One line of "How the night runs" in the Night preview: the time, the title, the details and a colour bar.</summary>
    public sealed record PreviewStep(string Time, string Title, string Detail, Brush Brush);

    public class StageView : Observable {
        private IReadOnlyList<StageLine> lines = Array.Empty<StageLine>();
        private IReadOnlyList<string> warnings = Array.Empty<string>();
        private string title;
        private string hint;
        private string emptyText;
        public int Number { get; init; }
        public Brush Brush { get; init; }
        private bool switchedOff;
        /// <summary>The whole stage is switched off in the Advanced Sequencer: nothing in it runs.</summary>
        public bool SwitchedOff { get => switchedOff; set { if (Set(ref switchedOff, value)) { Raise(nameof(CountText)); } } }
        public string Title { get => title; set => Set(ref title, value); }
        public string Hint { get => hint; set => Set(ref hint, value); }
        public string EmptyText { get => emptyText; set => Set(ref emptyText, value); }
        public IReadOnlyList<StageLine> Lines { get => lines; set { if (!lines.SequenceEqual(value)) { lines = value; Raise(); Raise(nameof(CountText)); } } }
        /// <summary>Shown in the heading, also while the stage is collapsed: "8 steps" or "2 triggers".</summary>
        public string CountText {
            get {
                var off = lines.Count(l => l.Disabled);
                var text = Number == 3 ? $"{lines.Count} trigger{(lines.Count == 1 ? "" : "s")}" : $"{lines.Count} step{(lines.Count == 1 ? "" : "s")}";
                return SwitchedOff ? text + " · switched off" : off > 0 ? text + $" · {off} disabled" : text;
            }
        }
        public IReadOnlyList<string> Warnings { get => warnings; set { if (!warnings.SequenceEqual(value)) { warnings = value; Raise(); } } }
    }

    public sealed record StepChip(string Text, bool HasNext);

    public class KeepItem : Observable {
        private readonly PlannerOptions options;
        public KeepItem(string device, PlannerOptions options) {
            Device = device;
            this.options = options;
        }
        public string Device { get; }
        public string Label => Device == "Switch" ? "Switch hub" : Device;
        public bool Locked => (Device == "Safety Monitor" && options.RunMode == RunMode.WithSafety) || (Device == "Dome" && options.RunMode == RunMode.WithDome);
        public string Note => !Locked ? null : Device == "Dome" ? "required with dome" : "required with safety";
        public bool IsChecked {
            get => options.Keeps(Device);
            set {
                if (Locked) { return; }
                if (value && !options.KeepConnected.Contains(Device)) { options.KeepConnected.Add(Device); }
                if (!value) { options.KeepConnected.Remove(Device); }
                Raise();
            }
        }
        public void Refresh() { Raise(nameof(IsChecked)); Raise(nameof(Locked)); Raise(nameof(Note)); }
    }

    /// <summary>The plugin logo (dome, gauge arc, stars) as a single-colour shape, so NINA can paint it white when the panel is shown and grey when it is not, like its other toolbar icons.</summary>
    internal static class PlannerIcon {
        public static GeometryGroup Create() {
            var group = new GeometryGroup { FillRule = FillRule.Nonzero };
            // gauge arc (a filled band, 512-unit logo coordinates)
            group.Children.Add(Geometry.Parse("F1 M 96,273 A 169,169 0 0 1 415,273 L 400.4,278.4 A 153,153 0 0 0 111.6,278.4 Z"));
            group.Children.Add(Dot(342, 182, 22));
            group.Children.Add(Dot(130, 120, 8));
            group.Children.Add(Dot(380, 105, 7));
            group.Children.Add(Dot(420, 190, 6));
            // dome with its slit cut out, and the base bar
            group.Children.Add(Geometry.Parse("F0 M 157,437 L 157,400 A 100,100 0 0 1 357,400 L 357,437 Z M 240,312 L 240,398 L 273,398 L 273,312 Z"));
            group.Children.Add(Geometry.Parse("F1 M 136,436 L 377,436 L 377,453 L 136,453 Z"));
            group.Freeze();
            return group;
        }

        private static Geometry Dot(double x, double y, double r) => new EllipseGeometry(new Point(x, y), r, r);
    }

    /// <summary>The Observatory Planner panel (Imaging tab, can float in its own window).</summary>
    [Export(typeof(IDockableVM))]
    public class PlannerDockableVM : DockableVM {
        private readonly PlannerService planner;
        private readonly WorkflowFiles workflows;
        private PlannerTarget selectedTarget;
        private string rotateAfWarning;
        private bool? safe;
        private readonly DispatcherTimer refreshTimer;
        private readonly DispatcherTimer saveTimer;

        [ImportingConstructor]
        public PlannerDockableVM(IProfileService profileService, PlannerService planner) : base(profileService) {
            this.planner = planner;
            workflows = planner.Workflows;
            Title = "Observatory Planner";
            ImageGeometry = PlannerIcon.Create();

            GapMountChoices = new[] { new Choice(GapMountAction.KeepTracking, "Keep tracking"), new Choice(GapMountAction.StopTrackingAndPark, "Stop tracking and Park"), new Choice(GapMountAction.StopTrackingAndFindHome, "Stop tracking and Find home") };
            BinningChoices = new[] { "1x1", "2x2", "3x3", "4x4" };
            ExposureTypeChoices = new[] {
                new Choice(ExposureType.Light, "Light"), new Choice(ExposureType.Dark, "Dark"), new Choice(ExposureType.Bias, "Bias"),
                new Choice(ExposureType.Flat, "Flat")
            };
            KeepItems = NinaPlannerHardware.Devices.Select(d => new KeepItem(d, Options)).ToList();
            Brush[] stageBrushes = { PlannerBrushes.Safe, PlannerBrushes.Info, PlannerBrushes.Accent, PlannerBrushes.Unsafe };
            Stages = new ObservableCollection<StageView>(Enumerable.Range(1, 4).Select(n => new StageView { Number = n, Brush = stageBrushes[n - 1] }));

            RunCommand = new Command(Run);
            AddEmptyCommand = new Command(AddEmpty);
            AddFromFramingCommand = new Command(() => AddFromFraming(mosaic: false));
            AddMosaicCommand = new Command(() => AddFromFraming(mosaic: true));
            DuplicateCommand = new Command(Duplicate, _ => SelectedTarget != null);
            MoveUpCommand = new Command(() => MoveTarget(-1), _ => SelectedTarget != null && Targets.IndexOf(SelectedTarget) > 0);
            MoveDownCommand = new Command(() => MoveTarget(1), _ => SelectedTarget != null && Targets.IndexOf(SelectedTarget) < Targets.Count - 1);
            DeleteCommand = new Command(DeleteTarget, _ => SelectedTarget != null);
            TargetSettingsCommand = new Command(p => OpenTargetSettings(p as PlannerTarget ?? SelectedTarget, isNew: false), _ => SelectedTarget != null || _ is PlannerTarget);
            AddExposureCommand = new Command(AddExposure, _ => SelectedTarget != null);
            DeleteExposureCommand = new Command(DeleteExposure);
            ExposureUpCommand = new Command(p => MoveExposure(p, -1));
            ExposureDownCommand = new Command(p => MoveExposure(p, 1));
            ResetProgressCommand = new Command(ResetProgress, _ => SelectedTarget != null);
            ToggleNightPreviewCommand = new Command(() => ShowNightPreview = !ShowNightPreview);
            RefreshPreviewCommand = new Command(RefreshPreview);
            NewListCommand = new Command(NewList);
            OpenListCommand = new Command(OpenList);
            SaveListCommand = new Command(SaveList);
            SaveListAsCommand = new Command(SaveListAs);
            OpenWorkflowCommand = new Command(OpenWorkflow);
            SaveWorkflowCommand = new Command(() => SaveWorkflow(askName: false), _ => planner.ActiveContainer != null);
            SaveWorkflowAsCommand = new Command(() => SaveWorkflow(askName: true), _ => planner.ActiveContainer != null);
            LoadDefaultWorkflowCommand = new Command(ChooseDefaultWorkflow);
            EditInSequencerCommand = new Command(EditInSequencer);
            RefreshStagesCommand = new Command(RefreshStages);
            AutofocusCommand = new Command(() => planner.RequestAutofocus(), _ => planner.IsRunning && planner.Phase == PlannerPhase.Imaging);
            PauseNowCommand = new Command(() => planner.RequestPause(PauseKind.Now), _ => PauseEnabled);
            PauseAfterFrameCommand = new Command(() => planner.RequestPause(PauseKind.AfterFrame), _ => PauseEnabled);
            CancelPauseCommand = new Command(() => planner.CancelPause(), _ => planner.PausePending);
            ResumeCommand = new Command(() => planner.Resume(), _ => planner.IsPaused && !planner.IsRunning);
            GoOptionsCommand = new Command(() => SelectedPlannerTab = 2);
            GoInfoCommand = new Command(() => SelectedPlannerTab = 3);
            ApplyDefaultsToAllCommand = new Command(ApplyDefaultsToAll);
            ResetConfirmationsCommand = new Command(() => { Options.ConfirmDeleteTarget = true; Options.ConfirmDeleteExposure = true; });
            ResetTextSizeCommand = new Command(() => Options.PanelTextSize = 10);
            DismissEndProblemsCommand = new Command(() => planner.SetEndProblems(null));
            DismissWarningCommand = new Command(p => {
                if (p is not string text || !dismissed.Add(text)) { return; }
                RaisePropertyChanged(nameof(NoSafetyWarningShown));
                UpdateRotateWarning();
                RefreshStages();
                RaisePropertyChanged(nameof(TabHasWarnings));
            });

            planner.PropertyChanged += (_, e) => Ui.Run(() => ServiceChanged(e.PropertyName));
            planner.ActiveContainerChanged += (_, _) => Ui.Run(() => { RefreshStages(); RaiseWorkflow(); });
            planner.ShowPlannerTabRequested = tab => { SelectedPlannerTab = tab; DockSelector.Select(this, Title); };
            planner.DialogRequested = name => Application.Current?.Dispatcher.BeginInvoke(new Action(() => OpenDialog(name)));
            planner.ShowPanelRequested = () => {
                IsVisible = true;
                try { planner.Nina.Application.ChangeTab(ApplicationTab.IMAGING); } catch (Exception ex) { Logger.Error(ex); }
                // the dock creates its tabs once the Imaging tab is shown; select ours after that
                Application.Current?.Dispatcher.BeginInvoke(new Action(() => DockSelector.Select(this, Title)), DispatcherPriority.ContextIdle);
            };
            lastMode = Options.RunMode;
            Options.PropertyChanged += (_, e) => OptionChanged(e.PropertyName);
            Options.KeepConnected.CollectionChanged += (_, _) => { foreach (var k in KeepItems) { k.Refresh(); } RaisePropertyChanged(nameof(KeepChips)); RefreshStages(); };

            WatchTargets();
            SelectedTarget = Targets.FirstOrDefault();
            RefreshStages();

            // The stages are edited in NINA's own sequencer, and the safety monitor changes on its own: keep both current.
            // NINA creates plugin view models on a background thread: the timers must run on the UI thread's dispatcher,
            // or they never tick (a DispatcherTimer belongs to the thread that creates it).
            var ui = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
            refreshTimer = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromSeconds(3) };
            refreshTimer.Tick += (_, _) => {
                RefreshStages();
                RefreshSafety();
                RaisePropertyChanged(nameof(GuidingLimitArcsec));
                RaisePropertyChanged(nameof(MountIsGss));
                RaisePropertyChanged(nameof(HasFilterWheel));
                RaisePropertyChanged(nameof(TargetChips));
                RaisePropertyChanged(nameof(FilterColumnChars));
                RaisePropertyChanged(nameof(MissingDevicesNote));
                // save the workflow whenever it changes, so a NINA restart brings back the exact stages
                if (!planner.IsRunning) {
                    try { if (workflows.AutoSave()) { RaiseWorkflow(); } } catch (Exception ex) { Logger.Error(ex); }
                }
            };
            refreshTimer.Start();
            // Edits are saved automatically, a moment after the last change.
            saveTimer = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromSeconds(1) };
            saveTimer.Tick += (_, _) => { saveTimer.Stop(); try { planner.SaveTargets(); } catch (Exception ex) { Logger.Error(ex); } };
            // The Night preview is worked out a moment after the last edit, and only while it is shown.
            previewTimer = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromMilliseconds(400) };
            previewTimer.Tick += (_, _) => { previewTimer.Stop(); RefreshPreview(); };
        }

        // ---------- night preview ----------
        private readonly DispatcherTimer previewTimer;
        private bool showNightPreview;
        private int previewDay;
        private NightPreview preview;
        private IReadOnlyList<PreviewStep> previewSteps = Array.Empty<PreviewStep>();
        private IReadOnlyList<string> previewNotes = Array.Empty<string>();
        private string previewTitle = "", previewSummary = "";

        public ICommand ToggleNightPreviewCommand { get; }
        public ICommand RefreshPreviewCommand { get; }

        /// <summary>The right-hand box of the Targets tab shows how the night would run for the ticked targets instead of the selected target.</summary>
        public bool ShowNightPreview {
            get => showNightPreview;
            set { showNightPreview = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(ShowTargetDetails)); if (value) { RefreshPreview(); } }
        }
        public bool ShowTargetDetails => !showNightPreview;
        /// <summary>0 tonight (or the coming night), 1 the night after.</summary>
        public int PreviewDay { get => previewDay; set { previewDay = Math.Max(0, Math.Min(1, value)); RaisePropertyChanged(); RefreshPreview(); } }
        public NightPreview Preview { get => preview; private set { preview = value; RaisePropertyChanged(); } }
        public IReadOnlyList<PreviewStep> PreviewSteps { get => previewSteps; private set { previewSteps = value; RaisePropertyChanged(); } }
        public IReadOnlyList<string> PreviewNotes { get => previewNotes; private set { previewNotes = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(HasPreviewNotes)); } }
        public bool HasPreviewNotes => previewNotes.Count > 0;
        public string PreviewTitle { get => previewTitle; private set { previewTitle = value; RaisePropertyChanged(); } }
        public string PreviewSummary { get => previewSummary; private set { previewSummary = value; RaisePropertyChanged(); } }
        public string PreviewFootnote => $"An estimate with the planner's own rules: it allows {NightPreview.Duration(NightPreview.DefaultSetup)} per target to slew, center and guide, and about {NightPreview.FrameOverhead.TotalSeconds:0} s per frame. Weather, an unsafe signal, autofocus and meridian flips are not known. Progress already taken is counted.";

        // the site, time zone and clock of the preview: the NINA profile and this PC, unless a test sets them
        internal Site? PreviewSite;
        internal Func<DateTime, DateTime> PreviewToUtc;
        internal Func<DateTime> PreviewNow;

        private void SchedulePreview() {
            if (!showNightPreview) { return; }
            previewTimer.Stop();
            previewTimer.Start();
        }

        private void RefreshPreview() {
            previewTimer.Stop();
            try {
                var site = PreviewSite ?? planner.Site;
                var now = PreviewNow?.Invoke() ?? DateTime.Now;
                var toUtc = PreviewToUtc ?? (l => l.ToUniversalTime());
                var night = NightPlan.For(site, now, toUtc);
                DateTime? fromNow = now;
                if (night.Dawn is DateTime dawn && now >= dawn) { night = NightPlan.For(site, night.NightStart.AddDays(1), toUtc); fromNow = null; }
                if (previewDay == 1) { night = NightPlan.For(site, night.NightStart.AddDays(1), toUtc); fromNow = null; }
                // the Night setting (the Sun limit chosen in Options) defines the night here, whether its box is ticked or not
                var nightOptions = new PlannerOptions(); nightOptions.CopyFrom(Options); nightOptions.NightLimitEnabled = true;
                var selector = new TargetSelector(site, nightOptions) { ToUtc = toUtc };
                var p = NightPreview.Build(Targets, selector, night, fromNow);
                Preview = p;
                PreviewTitle = $"Night of {night.NightStart:ddd yyyy-MM-dd}" + (p.FromNow ? " · from now" : "");
                PreviewSummary = p.Runs.Count == 0
                    ? (p.HasTargets ? "No target can be imaged in this night." : "No ticked target with exposures.")
                    : $"≈ {NightPreview.Duration(p.Imaging)} of imaging in {NightPreview.Duration(p.Dark)} of darkness · idle {NightPreview.Duration(p.Idle)}";
                PreviewSteps = BuildSteps(p);
                PreviewNotes = p.Notes.Select(n => $"⚠ {n.Target.Name} {n.Text}.").Distinct().ToList();
            } catch (Exception ex) {
                Logger.Error(ex);
                PreviewTitle = "The preview could not be worked out.";
                PreviewSteps = Array.Empty<PreviewStep>();
                PreviewNotes = Array.Empty<string>();
            }
            RaisePropertyChanged(nameof(PreviewFootnote));
        }

        private IReadOnlyList<PreviewStep> BuildSteps(NightPreview p) {
            Brush BrushOf(PlannerTarget t) {
                var b = new SolidColorBrush(NightTimeline.ColorOf(Targets.IndexOf(t)));
                b.Freeze();
                return b;
            }
            var steps = new List<(DateTime At, PreviewStep Step)>();
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            steps.Add((p.Begin.AddTicks(-1), new PreviewStep(p.Begin.ToString("HH:mm", inv), "1 Begin", p.FromNow ? "from now, when it is safe" : "when it is dark and safe", PlannerBrushes.Safe)));
            foreach (var w in p.Waits) {
                steps.Add((w.From, new PreviewStep(w.From.ToString("HH:mm", inv), "Waiting for " + w.Next.Name, $"until {w.To:HH:mm} ({NightPreview.Duration(w.To - w.From)})", PlannerBrushes.Muted)));
            }
            foreach (var r in p.Runs) {
                var detail = $"{r.Start:HH:mm} to {r.End:HH:mm} · {r.Frames} frames · {NightPreview.Duration(r.End - r.Start)}\n{r.Why}\n{r.Ended}";
                steps.Add((r.Start, new PreviewStep(r.Start.ToString("HH:mm", inv), $"{Targets.IndexOf(r.Target) + 1} {r.Target.Name}", detail, BrushOf(r.Target))));
            }
            var ordered = steps.OrderBy(s => s.At).Select(s => s.Step).ToList();
            if (p.Runs.Count > 0) {
                var end = p.Runs.Max(r => r.End);
                var atDawn = end >= p.DarkTo.AddMinutes(-15);
                ordered.Add(new PreviewStep(end.ToString("HH:mm", inv), "4 End", atDawn ? "at the end of the night" : p.AllDone ? "all targets are finished" : "nothing more can be imaged tonight", PlannerBrushes.Unsafe));
                var free = p.DarkTo - end;
                var nightEnd = free > TimeSpan.FromMinutes(5)
                    ? $"{NightPreview.Duration(free)} free: " + (p.AllDone ? $"every target is finished at {end:HH:mm}, before the night ends" : $"no target can be imaged after {end:HH:mm} (their windows are closed)")
                    : "the targets use the whole night";
                ordered.Add(new PreviewStep(p.DarkTo.ToString("HH:mm", inv), "Night ends", nightEnd, PlannerBrushes.Muted));
            }
            return ordered;
        }

        private int selectedPlannerTab;
        /// <summary>0 Targets, 1 Sequence, 2 Options (opened with the gear), 3 Info (opened with the !).</summary>
        public int SelectedPlannerTab {
            get => selectedPlannerTab;
            set {
                selectedPlannerTab = value;
                RaisePropertyChanged();
                if (value == 1) { RefreshStages(); }
                RaisePropertyChanged(nameof(TabHasWarnings));
            }
        }

        /// <summary>The tab shown has a warning (not closed): a red ⚠ in front of the status text jumps to it.</summary>
        public bool TabHasWarnings => SelectedPlannerTab switch {
            0 => !string.IsNullOrEmpty(RotateAfWarning) || !string.IsNullOrEmpty(ManualFilterWarning) || !string.IsNullOrEmpty(Stage2Warning),
            1 => Stages.Any(s => s.Warnings.Count > 0),
            3 => NoSafetyWarningShown,
            _ => false
        };

        /// <summary>The whole panel is scaled for the text size; NINA's own text is 12.</summary>
        public double PanelScale => Options.PanelTextSize / 12.0;

        public PlannerOptions Options => planner.Options;
        public ObservableCollection<PlannerTarget> Targets => planner.Targets;

        // ---------- status strip and phase chain ----------
        public bool IsRunning => planner.IsRunning;
        public string RunButtonText => planner.IsRunning || planner.IsPaused ? "■ Stop" : (UsesSafety ? "▶ Run forever" : "▶ Run");
        public string RunButtonTip => planner.IsRunning || planner.IsPaused
            ? "Stop: the frame being taken is dropped, 4 End runs (park, close, warm, power off) and the run ends."
            : "Start the night loop.";
        /// <summary>Running or paused: the main button is a Stop button (red outline).</summary>
        public bool StopShown => planner.IsRunning || planner.IsPaused;

        // the Pause button: Pause (menu) while running, Pausing… while a pause is due, Start sequence while paused
        public bool IsPaused => planner.IsPaused && !planner.IsRunning;
        public bool PauseShown => planner.IsRunning && !planner.PausePending;
        public bool PausingShown => planner.IsRunning && planner.PausePending;
        /// <summary>4 End always runs to the end (park, close, warm, power off), so it can't be paused.</summary>
        public bool PauseEnabled => planner.PauseAllowed && planner.Phase != PlannerPhase.End;
        public string PauseTip => planner.Phase == PlannerPhase.End
            ? "4 End is running: it always runs to the end (park, close, warm, power off), so it can't be paused."
            : !planner.PauseAllowed
                ? "Pause is available once 1 Begin has started. While waiting for safe or for the next night nothing is powered: use Stop, and Run when you're ready."
                : "Pause the run: everything stays powered and on target. Start sequence continues.";
        /// <summary>The guiding limit in arcseconds, from PHD2's pixel scale.</summary>
        public string GuidingLimitArcsec => planner.GuiderPixelScale is double scale
            ? $"≈ {Options.GuidingLimitPixels * scale:0.00}″ with PHD2's pixel scale of {scale:0.00}″/px"
            : "The limit in arcseconds is shown here while PHD2 is connected";

        /// <summary>NINA's mount is GS Server: the mount recovery options apply.</summary>
        public bool MountIsGss => planner.MountIsGss;

        /// <summary>4 End steps that failed the last time it ran, or null.</summary>
        public string EndProblems => planner.EndProblems;

        /// <summary>Devices that stay connected and have been missing too long during a run or pause (recovery keeps trying), or null.</summary>
        public string DeviceProblem => planner.DeviceProblem;

        /// <summary>
        /// While stopped: the devices that stay connected which are not connected (the planner does not reconnect them then;
        /// Run connects them), or null.
        /// </summary>
        public string MissingDevicesNote {
            get {
                if (planner.IsRunning || planner.IsPaused) { return null; }
                var missing = planner.MissingKeptDevices();
                return missing.Count == 0 ? null : $"Not connected: {string.Join(", ", missing)}. Run connects them.";
            }
        }

        public string StatusText {
            get {
                if (planner.IsPaused && !planner.IsRunning) {
                    if (planner.PausePoint?.BeginDone is int done && planner.PauseNote == null) {
                        return $"Paused during 1 Begin, after step {done}. Press Start sequence to continue 1 Begin from step {done + 1}.";
                    }
                    var where = planner.PausePoint?.TargetName != null ? $"Paused on {planner.PausePoint.TargetName}." : "Paused.";
                    return planner.PauseNote != null ? $"{where} {planner.PauseNote}" : $"{where} Guiding stopped; tracking, dome and power stay on. Press Start sequence to continue.";
                }
                if (planner.IsRunning) { return planner.StatusText; }
                if (planner.Phase == PlannerPhase.Finished) { return UsesSafety ? planner.StatusText : "All targets are done and 4 End has run. Press Run to start again."; }
                if (planner.Phase == PlannerPhase.Stopped && planner.StatusText.Contains("error")) { return planner.StatusText; }
                return UsesSafety ? "Press Run forever to start the automatic night loop." : "Press Run to start: 1 Begin, then your targets, then 4 End.";
            }
        }

        public string PillText => planner.IsPaused && !planner.IsRunning ? "Paused"
            : !planner.IsRunning ? (planner.Phase == PlannerPhase.Finished ? "Finished" : "Stopped")
            : !UsesSafety ? "No safety monitor"
            : WithDomeMode ? (safe == true ? "Dome open" : safe == false ? "Dome not open" : "No dome data")
            : safe == true ? "Safe" : safe == false ? "Unsafe" : "No safety data";

        public Brush PillBrush => planner.IsPaused && !planner.IsRunning ? PlannerBrushes.Accent
            : !planner.IsRunning || !UsesSafety ? PlannerBrushes.Muted : safe == true ? PlannerBrushes.Safe : PlannerBrushes.Unsafe;

        /// <summary>The chip for the wait before 1 Begin: for the safety monitor to report safe, or for the dome to open.</summary>
        public string WaitChipText => WithDomeMode ? "Waiting for dome" : "Waiting for safe";

        private bool Step(params PlannerPhase[] phases) => planner.IsRunning && phases.Contains(planner.Phase);
        public bool StepWait => Step(PlannerPhase.WaitingForSafe, PlannerPhase.WaitingForNextNight, PlannerPhase.ClosedUp);
        public bool StepBegin => Step(PlannerPhase.Begin);
        public bool StepTarget => Step(PlannerPhase.Imaging) && !planner.IsTakingFrames;
        public bool StepImaging => Step(PlannerPhase.Imaging) && planner.IsTakingFrames;
        public bool StepEnd => Step(PlannerPhase.End);

        /// <summary>The stage running now, shown next to the state when the stage line does not fit; empty when nothing runs.</summary>
        public string CurrentStageText => StepWait ? WaitChipText : StepBegin ? "1 Begin" : StepTarget ? "2 Start of target" : StepImaging ? "Imaging + 3 triggers" : StepEnd ? "4 End" : "";

        private void ServiceChanged(string property) {
            switch (property) {
                case nameof(PlannerService.IsRunning):
                case nameof(PlannerService.Phase):
                case nameof(PlannerService.StatusText):
                case nameof(PlannerService.IsTakingFrames):
                case nameof(PlannerService.IsPaused):
                case nameof(PlannerService.PausePending):
                case nameof(PlannerService.PausePoint):
                case nameof(PlannerService.PauseNote):
                    RefreshSafety();
                    RaiseStatus();
                    RaisePropertyChanged(nameof(ListState));
                    CommandManager.InvalidateRequerySuggested();
                    break;
                case nameof(PlannerService.CurrentTarget):
                    RaisePropertyChanged(nameof(ListState));
                    break;
                case nameof(PlannerService.List):
                    WatchTargets();
                    RaisePropertyChanged(nameof(Targets));
                    RaisePropertyChanged(nameof(ListName));
                    SelectedTarget = Targets.FirstOrDefault();
                    RaiseTargets();
                    break;
                case nameof(PlannerService.AutofocusPending):
                    RaisePropertyChanged(nameof(AutofocusText));
                    RaisePropertyChanged(nameof(AutofocusWord));
                    break;
                case nameof(PlannerService.EndProblems):
                    RaisePropertyChanged(nameof(EndProblems));
                    break;
                case nameof(PlannerService.DeviceProblem):
                    RaisePropertyChanged(nameof(DeviceProblem));
                    break;
                case nameof(PlannerService.ListName):
                case nameof(PlannerService.ListPath):
                case nameof(PlannerService.ListDirty):
                    RaisePropertyChanged(nameof(ListName));
                    RaisePropertyChanged(nameof(ListSavedText));
                    RaisePropertyChanged(nameof(ListSavedIcon));
                    RaisePropertyChanged(nameof(ListSavedBrush));
                    break;
            }
        }

        private void RaiseStatus() {
            foreach (var p in new[] { nameof(IsRunning), nameof(RunButtonText), nameof(RunButtonTip), nameof(StopShown), nameof(IsPaused), nameof(PauseShown), nameof(PausingShown),
                nameof(PauseEnabled), nameof(PauseTip),
                nameof(StatusText), nameof(PillText), nameof(PillBrush),
                nameof(StepWait), nameof(StepBegin), nameof(StepTarget), nameof(StepImaging), nameof(StepEnd), nameof(CurrentStageText), nameof(CanChangeMode), nameof(ModeLocked) }) {
                RaisePropertyChanged(p);
            }
        }

        private void RefreshSafety() {
            bool? now = null;
            var dome = (Connected: false, Shutter: DomeShutter.None);
            try {
                if (Options.RunMode == RunMode.WithDome) {
                    dome = planner.DomeNow();
                    var read = DomeSafety.Read(dome.Connected, dome.Shutter);
                    if (read.Connected) { now = read.IsSafe; }
                } else {
                    var info = planner.Nina.SafetyMonitor.GetInfo();
                    if (info?.Connected == true) { now = info.IsSafe; }
                }
            } catch (Exception) { }
            if (dome.Connected != domeConnected || dome.Shutter != domeShutter) {
                domeConnected = dome.Connected;
                domeShutter = dome.Shutter;
                foreach (var p in new[] { nameof(DomeChipText), nameof(DomeMessage), nameof(DomeChipBrush), nameof(DomeProblems) }) { RaisePropertyChanged(p); }
            }
            if (now != safe) {
                safe = now;
                RaisePropertyChanged(nameof(PillText));
                RaisePropertyChanged(nameof(PillBrush));
            }
        }

        // ---------- targets ----------
        public string ListName => planner.ListName;
        /// <summary>Tooltip of the saved mark next to the list name.</summary>
        public string ListSavedText => planner.ListPath == null ? "Not saved yet" : planner.ListDirty ? "Saving…" : "Saved automatically";
        public string ListSavedIcon => planner.ListPath != null && !planner.ListDirty ? "✔" : "●";
        public Brush ListSavedBrush => planner.ListPath == null ? PlannerBrushes.Muted : planner.ListDirty ? PlannerBrushes.Accent : PlannerBrushes.Safe;

        /// <summary>
        /// Characters the Filter column fits: the longest filter name (of the filter wheel and of this target's rows, at most 12)
        /// plus one.
        /// </summary>
        public int FilterColumnChars => !HasFilterWheel ? 2 : FilterChoices.Concat(SelectedTarget?.Exposures.Select(e => e.Filter ?? "") ?? Enumerable.Empty<string>())
            .Select(f => Math.Min(12, f.Length)).DefaultIfEmpty(1).Max() + 1;

        public IReadOnlyList<string> FilterChoices => planner.FilterNames().DefaultIfEmpty("L").ToList();

        /// <summary>The NINA profile has a filter wheel; without one (a colour camera) the Filter column shows "—".</summary>
        public bool HasFilterWheel => planner.HasFilterWheel;
        public IReadOnlyList<string> BinningChoices { get; }
        public IReadOnlyList<Choice> ExposureTypeChoices { get; }
        /// <summary>The twilight limits, named as NINA names its times.</summary>
        public IReadOnlyList<Choice> SunLimitChoices { get; } = new[] {
            new Choice(SunLimit.AstronomicalDawn, "Dawn / Dusk (astronomical, −18°)"), new Choice(SunLimit.NauticalDawn, "Nautical Dawn / Dusk (−12°)"),
            new Choice(SunLimit.CivilDawn, "Civil Dawn / Dusk (−6°)"), new Choice(SunLimit.Sunrise, "Sunrise / Sunset")
        };

        public PlannerTarget SelectedTarget {
            get => selectedTarget;
            set {
                selectedTarget = value;
                RaisePropertyChanged();
                RaisePropertyChanged(nameof(HasSelection));
                RaisePropertyChanged(nameof(FilterChoices));
                RaisePropertyChanged(nameof(FilterColumnChars));
                RaiseDetail();
            }
        }
        public bool HasSelection => SelectedTarget != null;

        /// <summary>For the target list icons: the target being imaged now and the one the run is paused on.</summary>
        private int listVersion;
        /// <summary>Changes whenever a target or an exposure row is added, removed or moved, so the row numbers are worked out again.</summary>
        public int ListVersion { get => listVersion; private set { listVersion = value; RaisePropertyChanged(); } }

        public TargetListState ListState => new(
            planner.IsRunning && planner.Phase == PlannerPhase.Imaging ? planner.CurrentTarget?.Id : null,
            planner.IsPaused && !planner.IsRunning ? planner.PausePoint?.TargetId : null);

        /// <summary>The target the loop takes next: the first checked target that is not complete.</summary>
        public PlannerTarget NextTarget => Targets.FirstOrDefault(t => t.Enabled && !t.IsComplete);

        public string CoordinatesText => SelectedTarget == null ? "" : $"RA {CoordinateText.FormatRa(SelectedTarget.RaHours)} · Dec {CoordinateText.FormatDec(SelectedTarget.DecDegrees)}";

        public IReadOnlyList<string> TargetChips {
            get {
                var t = SelectedTarget;
                if (t == null) { return Array.Empty<string>(); }
                var chips = new List<string> {
                    t.IsCalibrationOnly ? "Calibration: no slew, no guiding"
                        : Options.Stage2Handler == Stage2Handler.AdvancedSequencer ? "Stage 2 in the sequencer"
                        : t.OnStart switch { OnStartAction.SlewAndCenter => "Slew and center", OnStartAction.SlewOnly => "Slew only", _ => "Stays where it is" },
                    t.Start.Enabled ? "starts at " + Constraint(t, t.Start, isStart: true) : WithDomeMode ? "starts when the dome is open" : WithSafety ? "starts when safe" : "starts when dark",
                    t.End.Enabled ? "ends at " + Constraint(t, t.End, isStart: false) : WithDomeMode ? "runs until the dome closes" : WithSafety ? "runs until unsafe" : "runs until dawn"
                };
                if (!t.IsCalibrationOnly && Options.Stage2Handler == Stage2Handler.Planner) { chips.Add(t.GuideOnStart ? "guided" : "not guided"); }
                // without a rotator in NINA's profile the rotation is not used: 2 Start of target only slews and centers
                if (t.Rotate) { chips.Add(planner.HasRotator ? $"Rotate {t.PositionAngle:0.#}°" : $"Rotate {t.PositionAngle:0.#}° · no rotator"); }
                return chips;
            }
        }

        /// <summary>A start / end chip with both the clock time and the altitude, for example "18:55 · 52° altitude" (the other one is worked out for tonight).</summary>
        private string Constraint(PlannerTarget t, TimeConstraint c, bool isStart) {
            var typed = c.By == ConstraintBy.Altitude ? $"{c.Altitude:0.#}° altitude" : c.Time.ToString(@"hh\:mm");
            try {
                var selector = new TargetSelector(PreviewSite ?? planner.Site, Options) { ToUtc = PreviewToUtc ?? (l => l.ToUniversalTime()) };
                var now = PreviewNow?.Invoke() ?? DateTime.Now;
                if (selector.ConstraintTime(t, c, isStart, now) is not DateTime at) { return typed; }
                return c.By == ConstraintBy.Altitude
                    ? $"{at:HH:mm} · {c.Altitude:0.#}° altitude"
                    : $"{at:HH:mm} · {selector.Altitude(t, at):0.#}° altitude";
            } catch (Exception) {
                return typed;
            }
        }

        public string RemainingText => SelectedTarget == null ? "" : $"{SelectedTarget.DoneFrames} of {SelectedTarget.TotalFrames} frames · {SelectedTarget.HoursRemaining:0.0} h remaining";

        public string RotateAfWarning { get => rotateAfWarning; private set { rotateAfWarning = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(TabHasWarnings)); } }

        private string stage2Warning;
        /// <summary>Stage 2 against "Stage 2 handled by" (ignored Center / Start Guiding steps, or nothing that moves or guides), as on the Targets tab.</summary>
        public string Stage2Warning { get => stage2Warning; private set { if (stage2Warning == value) { return; } stage2Warning = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(TabHasWarnings)); } }

        private string manualFilterWarning;
        /// <summary>NINA's Manual Filter Wheel with more than one filter in the ticked targets: the run pauses at each change.</summary>
        public string ManualFilterWarning { get => manualFilterWarning; private set { if (manualFilterWarning == value) { return; } manualFilterWarning = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(TabHasWarnings)); } }

        private void RaiseDetail() {
            RaisePropertyChanged(nameof(CoordinatesText));
            RaisePropertyChanged(nameof(TargetChips));
            RaisePropertyChanged(nameof(RemainingText));
            RaisePropertyChanged(nameof(FilterColumnChars));
        }

        private void RaiseTargets() {
            RaisePropertyChanged(nameof(NextTarget));
            RaiseDetail();
            SchedulePreview();
        }

        // ---------- equipment & safety ----------
        public IReadOnlyList<KeepItem> KeepItems { get; }
        public IReadOnlyList<string> KeepChips => KeepItems.Where(k => k.IsChecked).Select(k => k.Label).DefaultIfEmpty("None").ToList();
        public ObservableCollection<StageView> Stages { get; }
        public string ModeSummary => WithDomeMode ? "Run with dome" : WithSafety ? "Run with safety" : "Manual";
        public string CycleHint => WithDomeMode
            ? "Each stage is an Advanced Sequencer instruction set: edit it in NINA's sequencer with any instruction, including ones from other plugins. The dome closing at any point jumps to 4; after 4 the planner waits for the dome to open and starts again at 1. The observatory runs the dome: Open and Close Dome Shutter are switched off."
            : UsesSafety
            ? "Each stage is an Advanced Sequencer instruction set: edit it in NINA's sequencer with any instruction, including ones from other plugins. Unsafe at any point jumps to 4; after 4 the planner waits for safe and starts again at 1."
            : "Each stage is an Advanced Sequencer instruction set: edit it in NINA's sequencer with any instruction, including ones from other plugins. The run goes through your targets once and ends with 4.";

        public string WorkflowName => Options.WorkflowName ?? (planner.ActiveContainer == null ? "No workflow loaded" : "Untitled workflow");
        /// <summary>Tooltip of the saved mark next to the workflow name.</summary>
        public string WorkflowSavedText => planner.ActiveContainer == null ? "No workflow loaded: use \"Load a default workflow…\" in ⓘ Info"
            : WorkflowSaved ? "Saved in Workflows" : "Not saved yet";
        private bool WorkflowSaved => planner.ActiveContainer != null && Options.WorkflowName != null && File.Exists(workflows.PathFor(Options.WorkflowName));
        public string WorkflowSavedIcon => WorkflowSaved ? "✔" : "●";
        public Brush WorkflowSavedBrush => WorkflowSaved ? PlannerBrushes.Safe : PlannerBrushes.Muted;

        private void RaiseWorkflow() {
            RaisePropertyChanged(nameof(WorkflowName));
            RaisePropertyChanged(nameof(WorkflowSavedText));
            RaisePropertyChanged(nameof(WorkflowSavedIcon));
            RaisePropertyChanged(nameof(WorkflowSavedBrush));
        }

        // ---------- options ----------
        public bool WithSafety { get => Options.RunMode == RunMode.WithSafety; set { if (value) { ChangeMode(RunMode.WithSafety); } } }
        public bool WithoutSafety { get => Options.RunMode == RunMode.WithoutSafety; set { if (value) { ChangeMode(RunMode.WithoutSafety); } } }
        public bool WithDome { get => Options.RunMode == RunMode.WithDome; set { if (value) { ChangeMode(RunMode.WithDome); } } }
        /// <summary>The run loops every night and watches "safe" (the safety monitor, or the dome shutter).</summary>
        public bool UsesSafety => Options.UsesSafety;
        private bool WithDomeMode => Options.RunMode == RunMode.WithDome;
        public bool PlannerHandlesDome => Options.PlannerHandlesDome;
        /// <summary>The run mode can only be changed while nothing runs (not while paused either: the stages would be half done).</summary>
        public bool CanChangeMode => !planner.IsRunning && !planner.IsPaused;
        public bool ModeLocked => !CanChangeMode;
        public bool CanAutoStart => Options.CanAutoStart;
        public bool AutoStartBlocked => !Options.CanAutoStart;

        // ----- texts that follow the run mode (Options tab) -----
        public string SafeDelayText => WithDomeMode ? "the dome is open" : "it becomes safe";
        public string SafeDelayHint => WithDomeMode
            ? "The dome must stay open for the whole wait; if it closes, the wait starts again the next time it is open. 0 starts at once."
            : "It must stay safe for the whole wait; if it turns unsafe, the wait starts again the next time it is safe. 0 starts at once.";
        public string NightBeginBullet => WithDomeMode
            ? "• It does not start 1 Begin: with Run with dome, 1 Begin starts when the dome shutter is open."
            : "• It does not start 1 Begin: with a safety monitor 1 Begin starts when it reports safe; without one the built-in workflows wait for astronomical dusk (Wait for Time in 1 Begin).";
        public string NightOffBullet => WithDomeMode
            ? "• Off: the Sun is not considered; targets are limited by their own start and end settings, the horizon and the dome shutter."
            : "• Off: the Sun is not considered; targets are limited by their own start and end settings, the horizon and the safety monitor.";
        public string UnsafeTitle => WithDomeMode ? "When the dome closes during the night:" : "When it turns unsafe during the night:";
        public string CloseUpChoiceText => WithDomeMode
            ? "Close up and wait: stop guiding and park the mount; power, connections and camera cooling stay on"
            : "Close up and wait: stop guiding, park, close the dome; power, connections and camera cooling stay on";
        public string CloseUpTimerText => WithDomeMode ? "Run 4 End if the dome is still closed after " : "Run 4 End if it is still unsafe after ";
        public string CloseUpHint => WithDomeMode
            ? "The close-up also ends when nothing is left to image tonight. The morning time chosen here is separate from the Night setting above. When the dome is open again (after the wait after safe): unpark, autofocus before the first frame (with the autofocus option on), then 2 Start of target. Close-up starts once 1 Begin has finished; the dome closing during 1 Begin runs 4 End. If parking fails, 4 End runs at once. Stop while closed up runs 4 End."
            : "The close-up also ends when nothing is left to image tonight. The morning time chosen here is separate from the Night setting above. When it is safe again (after the wait after safe): open the dome, unpark, autofocus before the first frame (with the autofocus option on), then 2 Start of target. Close-up starts once 1 Begin has finished; unsafe during 1 Begin runs 4 End. If park or closing the dome fails, 4 End runs at once. Stop while closed up runs 4 End.";
        public string MountRecoveryText => WithoutSafety
            ? "Reconnect the mount (this starts GS Server), AutoHome with the home sensors through GS Server's API, unpark, then continue: an interrupted 1 Begin from its next step, otherwise 2 Start of target. Not during 4 End. While paused it runs when the run continues, and only if the mount is not connected."
            : "Reconnect the mount (this starts GS Server), AutoHome with the home sensors through GS Server's API, unpark, then continue: an interrupted 1 Begin from its next step, otherwise 2 Start of target. Not during 4 End. While paused, closed up or waiting it runs when the run continues, and only if the mount is not connected.";
        public string DeviceRecoveryText => WithDomeMode
            ? "For the safety monitor, switch, dome and weather (see Devices that stay connected): e.g. when their Alpaca server stops answering for a while, NINA tries once and then disconnects them. While the run is waiting, closed up or paused, the planner connects them again, and right away before running 4 End. A missing dome counts as not open in Run with dome. While the planner is stopped nothing is reconnected; the panel only shows what is not connected."
            : WithoutSafety
            ? "For the switch, dome and weather (see Devices that stay connected): e.g. when their Alpaca server stops answering for a while, NINA tries once and then disconnects them. While the run is paused, the planner connects them again, and right away before closing the roof, opening it again or running 4 End. While the planner is stopped nothing is reconnected; the panel only shows what is not connected."
            : "For the safety monitor, switch, dome and weather (see Devices that stay connected): e.g. when their Alpaca server stops answering for a while, NINA tries once and then disconnects them. While the run is waiting, closed up or paused, the planner connects them again, and right away before closing the roof, opening it again or running 4 End. A missing safety monitor always counts as unsafe. While the planner is stopped nothing is reconnected; the panel only shows what is not connected.";
        public string DomeModeNote => "In Run with dome, the shutter tells the planner that the dome is open, not that the weather is good. It only protects you if something else closes the dome.";

        // ----- Run with dome: the dome as the panel shows it -----
        private bool domeConnected;
        private DomeShutter domeShutter = DomeShutter.None;
        public bool DomeRowShown => WithDomeMode;
        public string DomeChipText => DomeSafety.StateText(domeConnected, domeShutter);
        public string DomeMessage => DomeSafety.Message(domeConnected, domeShutter);
        public Brush DomeChipBrush => !domeConnected || domeShutter == DomeShutter.None ? PlannerBrushes.Muted
            : domeShutter == DomeShutter.Open ? PlannerBrushes.Safe : domeShutter == DomeShutter.Opening ? PlannerBrushes.Accent : PlannerBrushes.Unsafe;
        /// <summary>Run with dome can't work (no dome in the profile, or the dome reports no shutter status).</summary>
        public IReadOnlyList<string> DomeProblems => WithDomeMode ? DomeSafety.StartProblems(planner.DomeConfigured, domeConnected, domeShutter) : Array.Empty<string>();
        public bool PlannerHandlesStage2 { get => Options.Stage2Handler == Stage2Handler.Planner; set { if (value) { Options.Stage2Handler = Stage2Handler.Planner; } } }
        public bool SequencerHandlesStage2 { get => Options.Stage2Handler == Stage2Handler.AdvancedSequencer; set { if (value) { Options.Stage2Handler = Stage2Handler.AdvancedSequencer; } } }
        /// <summary>"Close up and wait" is chosen: its time limit can be edited.</summary>
        public bool CloseUpOnUnsafe => Options.UnsafeAction == UnsafeAction.CloseUpAndWait;
        public IReadOnlyList<Choice> GapMountChoices { get; }
        public bool GapCloseDomeVisible => Options.GapMount == GapMountAction.StopTrackingAndPark && Options.PlannerHandlesDome;
        public IReadOnlyList<StepChip> GapWaitSteps => Chips(GapPlan.For(Options.GapMount, Options.GapCloseDome && Options.PlannerHandlesDome).Wait.Select(StepLabel));
        public IReadOnlyList<StepChip> GapResumeSteps => Chips(GapPlan.For(Options.GapMount, Options.GapCloseDome && Options.PlannerHandlesDome).Resume.Select(StepLabel).Append("2 Start of target"));
        public string GapResumeLabel => "At the next target's start time";
        public string GapHint => $"Shorter waits: guiding stops and the mount keeps tracking. Without a later target tonight the planner runs 4 End instead.";

        private static IReadOnlyList<StepChip> Chips(IEnumerable<string> steps) {
            var list = steps.ToList();
            return list.Select((s, i) => new StepChip(s, i < list.Count - 1)).ToList();
        }

        private static string StepLabel(GapStep s) => s switch {
            GapStep.StopGuiding => "Stop Guiding", GapStep.StopTracking => "Set Tracking · Stopped", GapStep.Park => "Park Scope",
            GapStep.FindHome => "Find Home", GapStep.CloseDome => "Close Dome Shutter", GapStep.OpenDome => "Open Dome Shutter", _ => "Unpark Scope"
        };

        public ICommand RunCommand { get; }
        public ICommand AddEmptyCommand { get; }
        public ICommand AddFromFramingCommand { get; }
        public ICommand AddMosaicCommand { get; }
        public ICommand DuplicateCommand { get; }
        public ICommand MoveUpCommand { get; }
        public ICommand MoveDownCommand { get; }
        public ICommand DeleteCommand { get; }
        public ICommand TargetSettingsCommand { get; }
        public ICommand AddExposureCommand { get; }
        public ICommand DeleteExposureCommand { get; }
        public ICommand ExposureUpCommand { get; }
        public ICommand ExposureDownCommand { get; }
        public ICommand ResetProgressCommand { get; }
        public ICommand NewListCommand { get; }
        public ICommand OpenListCommand { get; }
        public ICommand SaveListCommand { get; }
        public ICommand SaveListAsCommand { get; }
        public ICommand OpenWorkflowCommand { get; }
        public ICommand SaveWorkflowCommand { get; }
        public ICommand SaveWorkflowAsCommand { get; }
        public ICommand LoadDefaultWorkflowCommand { get; }
        public ICommand EditInSequencerCommand { get; }
        public ICommand RefreshStagesCommand { get; }
        public ICommand PauseNowCommand { get; }
        public ICommand PauseAfterFrameCommand { get; }
        public ICommand CancelPauseCommand { get; }
        public ICommand ResumeCommand { get; }
        public ICommand AutofocusCommand { get; }
        public string AutofocusText => planner.AutofocusPending ? "◎  Autofocus requested" : "◎  Autofocus";
        /// <summary>The Autofocus button's word, shown next to its ◎ when the pane is wide enough.</summary>
        public string AutofocusWord => planner.AutofocusPending ? "Autofocus requested" : "Autofocus";
        public ICommand GoOptionsCommand { get; }
        public ICommand GoInfoCommand { get; }
        public ICommand ApplyDefaultsToAllCommand { get; }
        public ICommand ResetConfirmationsCommand { get; }
        public ICommand ResetTextSizeCommand { get; }
        public ICommand DismissEndProblemsCommand { get; }
        /// <summary>✕ on a warning: hides that text until it changes or NINA restarts.</summary>
        public ICommand DismissWarningCommand { get; }
        private readonly HashSet<string> dismissed = new();
        public bool NoSafetyWarningShown => WithoutSafety && !dismissed.Contains("no-safety");

        /// <summary>Test hook: opens a dialog by name (it stays open until "close dialogs").</summary>
        private void OpenDialog(string name) {
            switch (name) {
                case "target settings": TargetSettingsCommand.Execute(SelectedTarget); break;
                case "planning tools": new PlanningToolsWindow(new TargetSettingsVM(planner, SelectedTarget, isNew: false)).ShowDialog(); break;
                case "load default": ChooseDefaultWorkflow(); break;
                case "delete target": DeleteTarget(); break;
                case "open list": OpenList(); break;
                case "report stages":
                    for (var n = 0; n < 4; n++) {
                        planner.Log.Info($"Panel stage {n + 1}: " + string.Join(" | ", Stages[n].Lines.Select(l => l.Name + l.SummaryText)));
                    }
                    break;
                default:
                    var parts = name.Split(' ');
                    if (parts.Length == 3 && int.TryParse(parts[2], out var i) && i >= 1 && i <= Targets.Count) {
                        var target = Targets[i - 1];
                        SelectedTarget = target;
                        if (parts[0] == "rename") { target.Name += " (renamed)"; }
                        if (parts[0] is "slew" or "center") {
                            var vm = new TargetSettingsVM(planner, target, isNew: false);
                            _ = vm.SlewNowAsync(center: parts[0] == "center");
                        }
                    }
                    break;
            }
        }

        // ---------- run ----------
        private async void Run() {
            if (planner.IsRunning || planner.IsPaused) {
                var (yes, _) = Ask.Confirm("Stop", "Stop the run? The frame being taken is dropped, then 4 End runs: park, close the dome, warm the camera and switch power off.", yes: "Stop and run 4 End", offerDontAsk: false);
                if (yes) { planner.Stop(); }
                return;
            }
            if (workflows.CurrentRoot() == null) {
                var name = WorkflowLibrary.DefaultFor(Options.RunMode);
                var answer = Ask.Choose("No workflow loaded",
                    $"No Observatory Planner workflow is loaded in the Advanced Sequencer. Load the \"{name}\" workflow and run? It replaces the sequence that is open in the Advanced Sequencer.",
                    Ask.Primary("Load and run", "run"), Ask.Cancel());
                if (answer != "run") { return; }
                if (!await LoadWorkflow(name, askToSave: false)) { return; }
            }
            planner.StartRun(StartKind.Normal);
        }

        // ---------- targets ----------
        private void AddEmpty() {
            var t = planner.NewTarget();
            Targets.Add(t);
            SelectedTarget = t;
            if (!OpenTargetSettings(t, isNew: true)) {
                Targets.Remove(t);
                SelectedTarget = Targets.LastOrDefault();
            }
        }

        /// <summary>Opens the ⚙ Target Settings popup. Returns false when it was cancelled.</summary>
        private bool OpenTargetSettings(PlannerTarget t, bool isNew) {
            if (t == null) { return false; }
            SelectedTarget = t;
            var ok = new TargetSettingsWindow(new TargetSettingsVM(planner, t, isNew)).ShowDialog() == true;
            RaiseTargets();
            return ok;
        }

        private void AddFromFraming(bool mosaic) {
            var framing = planner.Nina.FramingAssistant;
            var rects = framing?.CameraRectangles?.ToList();
            if (framing == null || !framing.RectangleCalculated || rects == null || rects.Count == 0) {
                Ask.Info("Add from Framing Assistant", "Frame a target in NINA's Framing tab first: search a target and load the image.");
                return;
            }
            var name = framing.DSO?.Name;
            if (string.IsNullOrWhiteSpace(name)) { name = "Framed target"; }
            // the camera rectangles carry the position angle; the outer Rectangle's DSOPositionAngle is never set by NINA
            if (!mosaic) { rects = rects.Take(1).ToList(); }
            PlannerTarget first = null;
            foreach (var r in rects) {
                var t = planner.NewTarget(rects.Count > 1 ? $"{name} {r.Name}" : name);
                t.RaHours = r.Coordinates.RA;
                t.DecDegrees = r.Coordinates.Dec;
                t.PositionAngle = r.DSOPositionAngle;
                // the angle is kept, but rotation is only ticked when NINA's profile has a rotator
                t.Rotate = Math.Abs(r.DSOPositionAngle) > 0.01 && planner.HasRotator;
                Targets.Add(t);
                first ??= t;
            }
            SelectedTarget = first;
        }

        private void Duplicate() {
            var copy = SelectedTarget.Clone(keepProgress: false);
            copy.Name += " (copy)";
            Targets.Insert(Targets.IndexOf(SelectedTarget) + 1, copy);
            SelectedTarget = copy;
        }

        private void MoveTarget(int direction) {
            var i = Targets.IndexOf(SelectedTarget);
            var j = i + direction;
            if (i < 0 || j < 0 || j >= Targets.Count) { return; }
            Targets.Move(i, j);
        }

        private void DeleteTarget() {
            var t = SelectedTarget;
            if (Options.ConfirmDeleteTarget) {
                var (yes, dontAsk) = Ask.Confirm("Delete target",
                    $"Delete \"{t.Name}\"? Its {t.Exposures.Count} exposure rows and progress ({t.DoneFrames} of {t.TotalFrames} frames) will be removed.");
                if (!yes) { return; }
                if (dontAsk) { Options.ConfirmDeleteTarget = false; }
            }
            var i = Targets.IndexOf(t);
            Targets.Remove(t);
            SelectedTarget = Targets.Count == 0 ? null : Targets[Math.Min(i, Targets.Count - 1)];
        }

        private void AddExposure() {
            var last = SelectedTarget.Exposures.LastOrDefault();
            SelectedTarget.Exposures.Add(last != null ? last.Clone(keepProgress: false) : new PlannerExposure { Filter = HasFilterWheel ? FilterChoices.First() : "" });
        }

        private void DeleteExposure(object p) {
            if (p is not PlannerExposure e || SelectedTarget == null) { return; }
            if (Options.ConfirmDeleteExposure) {
                var (yes, dontAsk) = Ask.Confirm("Delete exposure",
                    $"Delete the {e.Filter} {e.ExposureTime:0.#} s row from \"{SelectedTarget.Name}\"?" + (e.Done > 0 ? $" Its {e.Done} captured frames will no longer be counted." : ""));
                if (!yes) { return; }
                if (dontAsk) { Options.ConfirmDeleteExposure = false; }
            }
            SelectedTarget.Exposures.Remove(e);
        }

        private void MoveExposure(object p, int direction) {
            if (p is not PlannerExposure e || SelectedTarget == null) { return; }
            var list = SelectedTarget.Exposures;
            var i = list.IndexOf(e);
            var j = i + direction;
            if (i >= 0 && j >= 0 && j < list.Count) { list.Move(i, j); }
        }

        private void ResetProgress() {
            var (yes, _) = Ask.Confirm("Reset progress", $"Reset the progress of \"{SelectedTarget.Name}\" to 0 frames?", yes: "Reset", offerDontAsk: false);
            if (!yes) { return; }
            foreach (var e in SelectedTarget.Exposures) { e.Done = 0; }
        }

        private void ApplyDefaultsToAll() {
            var (yes, _) = Ask.Confirm("Apply to all targets",
                $"Set Delay first {Options.DefaultDelayFirst:0.#} s, Delay between {Options.DefaultDelayBetween:0.#} s and " +
                $"{(Options.DefaultOrder == ExposureOrder.RotateThroughFilters ? "Rotate through filters" : "Finish each row first")} on all {Targets.Count} targets?",
                yes: "Apply", offerDontAsk: false);
            if (!yes) { return; }
            foreach (var t in Targets) {
                t.DelayFirst = Options.DefaultDelayFirst;
                t.DelayBetween = Options.DefaultDelayBetween;
                t.Order = Options.DefaultOrder;
            }
        }

        // ---------- target list files ----------
        private void NewList() {
            planner.SaveTargets();
            planner.NewTargets();
        }

        private void OpenList() {
            var dlg = new LibraryWindow("Open target list", "target lists", planner.Store.TargetsFolder, planner.ListPath, path => {
                var list = planner.Store.LoadTargetList(path);
                return $"{list.Targets.Count} target{(list.Targets.Count == 1 ? "" : "s")}";
            });
            if (dlg.ShowDialog() != true || dlg.Chosen == null) { return; }
            planner.SaveTargets();
            try { planner.OpenTargets(dlg.Chosen); } catch (Exception ex) { Ask.Info("Open target list", $"Could not open the target list: {ex.Message}"); }
        }

        private void SaveList() {
            if (planner.ListPath == null) { SaveListAs(); return; }
            planner.SaveTargets();
        }

        private void SaveListAs() {
            var name = Ask.Text("Save target list as", "Name", ListName == "Untitled" ? "" : ListName, ValidName);
            if (name == null) { return; }
            var path = planner.DefaultPathFor(name);
            if (File.Exists(path) && !string.Equals(path, planner.ListPath, StringComparison.OrdinalIgnoreCase)
                && Ask.Choose("Save target list as", $"\"{name}\" already exists. Replace it?", Ask.Danger("Replace", "yes"), Ask.Cancel()) != "yes") { return; }
            planner.SaveTargets(path, name);
        }

        private static string ValidName(string name) =>
            string.IsNullOrWhiteSpace(name) ? "Enter a name." : name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? "A name can't contain \\ / : * ? \" < > |" : null;

        private readonly HashSet<object> watched = new();

        /// <summary>Saves the target list a moment after any edit (progress is also saved after every frame).</summary>
        private void WatchTargets() {
            void Changed(object s, EventArgs e) {
                Ui.Run(() => {
                    if (e is System.Collections.Specialized.NotifyCollectionChangedEventArgs) { ListVersion++; }
                    RaiseTargets();
                    UpdateRotateWarning();
                    saveTimer?.Stop();
                    saveTimer?.Start();
                });
            }
            void Watch(PlannerTarget t) {
                if (!watched.Add(t)) { return; }
                t.PropertyChanged += (s, e) => Changed(s, e);
                t.Start.PropertyChanged += (s, e) => Changed(s, e);
                t.End.PropertyChanged += (s, e) => Changed(s, e);
                t.Exposures.CollectionChanged += (s, e) => Changed(s, e);
            }
            foreach (var t in Targets) { Watch(t); }
            Targets.CollectionChanged += (s, e) => {
                foreach (var t in Targets) { Watch(t); }
                Changed(s, e);
            };
            UpdateRotateWarning();
        }

        private List<string> WarningsFor(StageKind kind, IReadOnlyList<StageEntry> entries, bool stageOff = false) =>
            StageChecks.Check(kind, entries, Options)
                .Concat(kind == StageKind.TargetStart ? StageChecks.Stage2(Targets, entries, Options, stageOff) : Array.Empty<string>())
                .Where(w => !dismissed.Contains(w)).ToList();

        private void UpdateRotateWarning() {
            // stage 2's warnings name the targets, so they follow target edits too
            if (planner.ActiveContainer?.Stage(StageKind.TargetStart) is { } stage2 && Stages.Count > 1) {
                var entries = WorkflowLibrary.Describe(stage2);
                Stages[1].Warnings = WarningsFor(StageKind.TargetStart, entries, stage2.Status == SequenceEntityStatus.DISABLED);
                var conflict = string.Join(" ", StageChecks.Stage2(Targets, entries, Options, stage2.Status == SequenceEntityStatus.DISABLED));
                Stage2Warning = conflict.Length == 0 || dismissed.Contains(conflict) ? null : conflict;
                RaisePropertyChanged(nameof(TabHasWarnings));
            } else {
                Stage2Warning = null;
            }
            var triggers = WorkflowLibrary.Describe(planner.ActiveContainer?.Stage(StageKind.Triggers));
            var warning = StageChecks.RotateWithFilterAf(Targets, triggers);
            RotateAfWarning = warning != null && dismissed.Contains(warning) ? null : warning;
            var manual = StageChecks.ManualFilterWheel(Targets, planner.ManualFilterWheel);
            ManualFilterWarning = manual != null && dismissed.Contains(manual) ? null : manual;
        }

        // ---------- workflow (the four stages) ----------
        private async void ChooseDefaultWorkflow() {
            var choices = WorkflowLibrary.Names.Select(n => new AskChoice {
                Name = n, Description = WorkflowLibrary.Notes.TryGetValue(n, out var note) ? note : "", IsSelected = n == WorkflowLibrary.DefaultFor(Options.RunMode)
            }).ToList();
            var (result, choice) = Ask.Pick("Load a default workflow",
                "Replaces the four stages with a starter set. You can edit every instruction afterwards in the Advanced Sequencer.",
                choices, Ask.Primary("Load", "load"), Ask.Cancel());
            if (result != "load" || choice == null) { return; }
            await LoadWorkflow(choice, askToSave: true);
        }

        private async System.Threading.Tasks.Task<bool> LoadWorkflow(string name, bool askToSave) {
            if (name == null) { return false; }
            if (askToSave && !SaveBeforeReplace()) { return false; }
            await ConnectSwitchHub();
            var container = WorkflowLibrary.Build(name, planner);
            planner.Nina.Sequence.SetAdvancedSequence(WorkflowLibrary.NewSequence(container));
            var modeAfter = WorkflowLibrary.ModeAfterLoading(name, Options.RunMode);
            if (Options.RunMode != modeAfter) { Options.RunMode = modeAfter; }
            Options.WorkflowName = name;
            RefreshStages();
            RaiseWorkflow();
            return true;
        }

        /// <summary>
        /// The default workflows name their power switches; NINA stores a switch by its position on the hub, which is only
        /// known while the hub is connected. The hub stays connected during runs anyway (Keep connected).
        /// </summary>
        private async System.Threading.Tasks.Task ConnectSwitchHub() {
            try {
                if (planner.Nina.Switches.GetInfo()?.Connected == true) { return; }
                var connect = planner.Nina.Switches.Connect();
                await System.Threading.Tasks.Task.WhenAny(connect, System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(30)));
            } catch (Exception ex) { Logger.Error(ex); }
            if (planner.Nina.Switches.GetInfo()?.Connected != true) {
                Ask.Info("Switch hub not connected",
                    "The switch hub could not be connected, so the power switches are set by position (1st to 7th switch). Check each Set Switch Value in the Advanced Sequencer, or connect the hub and load the workflow again.");
            }
        }

        /// <summary>Offers to save the current workflow before it is replaced. False when the user cancelled.</summary>
        private bool SaveBeforeReplace() {
            if (workflows.CurrentRoot() == null) { return true; }
            var answer = Ask.Choose("Save the current workflow?",
                "Save the four stages you have now before they are replaced?",
                Ask.Primary("Save as…", "save"), Ask.Plain("Don't save", "skip"), Ask.Cancel());
            if (answer == "cancel") { return false; }
            return answer != "save" || SaveWorkflow(askName: true);
        }

        private bool SaveWorkflow(bool askName) {
            var name = Options.WorkflowName;
            if (askName || name == null || WorkflowLibrary.Names.Contains(name)) {
                name = Ask.Text("Save workflow as", "Name", name != null && !WorkflowLibrary.Names.Contains(name) ? name : "My observatory", ValidName);
                if (name == null) { return false; }
                if (File.Exists(workflows.PathFor(name)) && name != Options.WorkflowName
                    && Ask.Choose("Save workflow as", $"\"{name}\" already exists. Replace it?", Ask.Danger("Replace", "yes"), Ask.Cancel()) != "yes") { return false; }
            }
            try {
                workflows.Save(name).GetAwaiter().GetResult();
                RaiseWorkflow();
                return true;
            } catch (Exception ex) {
                Logger.Error(ex);
                Ask.Info("Save workflow", $"Could not save the workflow: {ex.Message}");
                return false;
            }
        }

        private void OpenWorkflow() {
            var dlg = new LibraryWindow("Open workflow", "workflows", workflows.Folder, Options.WorkflowName == null ? null : workflows.PathFor(Options.WorkflowName), null);
            if (dlg.ShowDialog() != true || dlg.Chosen == null) { return; }
            if (!SaveBeforeReplace()) { return; }
            try {
                if (!workflows.Open(dlg.Chosen)) {
                    Ask.Info("Open workflow", "This version of N.I.N.A. does not let the planner open sequence files. Open it in NINA's Sequencer instead (Advanced Sequencer › Open).");
                    return;
                }
            } catch (Exception ex) {
                Logger.Error(ex);
                Ask.Info("Open workflow", $"Could not open the workflow: {ex.InnerException?.Message ?? ex.Message}");
                return;
            }
            RefreshStages();
            RaiseWorkflow();
        }

        private void EditInSequencer() {
            try {
                planner.Nina.Application.ChangeTab(ApplicationTab.SEQUENCE);
                planner.Nina.Sequence.SwitchToAdvancedView();
            } catch (Exception ex) { Logger.Error(ex); }
        }

        private static string ModeTitle(RunMode mode) => mode == RunMode.WithDome ? "Run with dome" : mode == RunMode.WithSafety ? "Run with safety" : "Manual";

        private void ChangeMode(RunMode mode) {
            if (Options.RunMode == mode) { return; }
            if (planner.IsRunning || planner.IsPaused) {
                Ask.Info("Run mode", "Stop the run before changing the run mode.");
                RaiseModeProperties();
                return;
            }
            var defaultName = WorkflowLibrary.DefaultFor(mode);
            var what = mode == RunMode.WithDome ? "running with the dome shutter as the safety signal (the dome steps are switched off)"
                : mode == RunMode.WithSafety ? "running with a safety monitor" : "running manually, without a safety monitor";
            var answer = Ask.Choose(ModeTitle(mode),
                $"Load the default workflow for {what} (\"{defaultName}\")? It replaces your four stages.",
                Ask.Primary("Load default workflow", "load"), Ask.Plain("Keep my stages", "keep"), Ask.Cancel());
            if (answer == "cancel") { RaiseModeProperties(); return; }
            Options.RunMode = mode;
            if (answer == "load") { _ = LoadWorkflow(defaultName, askToSave: true); }
        }

        private RunMode lastMode;

        /// <summary>Run with dome: the Open and Close Dome Shutter steps of the stages are switched off (the observatory runs the dome); when the mode changes back they are switched on again.</summary>
        private void ApplyDomeSteps() {
            var block = planner.ActiveContainer;
            if (block == null || planner.IsRunning) { return; }
            var names = new List<string>();
            foreach (var kind in new[] { StageKind.Begin, StageKind.TargetStart, StageKind.End }) {
                var stage = block.Stage(kind);
                if (stage == null) { continue; }
                names.AddRange(Options.PlannerHandlesDome ? DomeSteps.SwitchOn(stage) : DomeSteps.SwitchOff(stage));
            }
            if (names.Count > 0) { planner.Log.Info(Options.PlannerHandlesDome ? $"The planner runs the dome again: {string.Join(", ", names)} switched on" : $"Run with dome, the observatory runs the dome: {string.Join(", ", names)} switched off"); }
        }

        private void RaiseModeProperties() {
            foreach (var p in new[] { nameof(WithSafety), nameof(WithoutSafety), nameof(WithDome), nameof(UsesSafety), nameof(PlannerHandlesDome), nameof(CanChangeMode), nameof(ModeLocked), nameof(CanAutoStart), nameof(AutoStartBlocked),
                nameof(WaitChipText), nameof(CurrentStageText), nameof(SafeDelayText), nameof(SafeDelayHint), nameof(NightBeginBullet), nameof(NightOffBullet), nameof(UnsafeTitle), nameof(CloseUpChoiceText), nameof(CloseUpTimerText), nameof(CloseUpHint),
                nameof(MountRecoveryText), nameof(DeviceRecoveryText), nameof(GapCloseDomeVisible), nameof(GapWaitSteps), nameof(GapResumeSteps), nameof(DomeRowShown), nameof(DomeChipText), nameof(DomeMessage), nameof(DomeChipBrush), nameof(DomeProblems),
                nameof(NoSafetyWarningShown), nameof(ModeSummary), nameof(CycleHint), nameof(TargetChips), nameof(TabHasWarnings) }) { RaisePropertyChanged(p); }
            RaiseStatus();
        }

        private void OptionChanged(string property) {
            Ui.Run(() => {
                if (property == nameof(PlannerOptions.RunMode)) {
                    // leaving Run with dome: the dome steps the planner switched off are switched on again (entering it is done by RefreshStages)
                    if (lastMode == RunMode.WithDome && Options.RunMode != RunMode.WithDome) { ApplyDomeSteps(); }
                    lastMode = Options.RunMode;
                    RefreshSafety();
                    RaiseModeProperties();
                    foreach (var k in KeepItems) { k.Refresh(); }
                    RaisePropertyChanged(nameof(KeepChips));
                    RefreshStages();
                }
                if (property is nameof(PlannerOptions.GapMount) or nameof(PlannerOptions.GapCloseDome) or nameof(PlannerOptions.GapMinutes)) {
                    RaisePropertyChanged(nameof(GapCloseDomeVisible)); RaisePropertyChanged(nameof(GapWaitSteps)); RaisePropertyChanged(nameof(GapResumeSteps));
                }
                if (property == nameof(PlannerOptions.Stage2Handler)) { RefreshStages(); RaisePropertyChanged(nameof(PlannerHandlesStage2)); RaisePropertyChanged(nameof(SequencerHandlesStage2)); RaisePropertyChanged(nameof(TargetChips)); }
                if (property == nameof(PlannerOptions.WorkflowName)) { RaiseWorkflow(); }
                if (property == nameof(PlannerOptions.GuidingLimitPixels)) { RaisePropertyChanged(nameof(GuidingLimitArcsec)); }
                if (property == nameof(PlannerOptions.UnsafeAction)) { RaisePropertyChanged(nameof(CloseUpOnUnsafe)); }
                if (property == nameof(PlannerOptions.PanelTextSize)) { RaisePropertyChanged(nameof(PanelScale)); }
            });
        }

        public void RefreshStages() {
            // follow the block in the sequence that is open in the Advanced Sequencer (it may have been replaced or re-added)
            var block = workflows.FindBlock(out var known);
            if (known && !planner.IsRunning && !ReferenceEquals(block, planner.ActiveContainer)) {
                planner.Register(block);
                return; // Register raises ActiveContainerChanged, which refreshes again
            }
            var c = planner.ActiveContainer;
            var safety = UsesSafety;
            if (!Options.PlannerHandlesDome) { ApplyDomeSteps(); }
            string[] titles = {
                WithDomeMode ? "Begin: when the dome is open" : safety ? "Begin: when it becomes safe" : "Begin: when you press Run",
                "Start of each target",
                "While imaging: triggers",
                WithDomeMode ? "End: when the dome closes or finished" : safety ? "End: when unsafe or finished" : "End: when finished"
            };
            string[] hints = {
                WithDomeMode ? "Runs in the evening once the dome is open, and again after the dome has closed and opened. The observatory runs the dome: Open and Close Dome Shutter are switched off." : safety ? "Runs in the evening and after every weather interruption." : "Runs once at the start. The default workflows begin with Wait for Time (astronomical dusk).",
                "Runs when a target starts" + (safety ? (WithDomeMode ? ", and again when it resumes after the dome closed." : ", and again when it resumes after unsafe.") : ".")
                    + (Options.Stage2Handler == Stage2Handler.Planner
                        ? " The planner moves to the target and starts guiding from the target's settings; Center and Start Guiding here are ignored. Darks, bias and flats skip this stage."
                        : " Handled by the Advanced Sequencer: add the Center and Start Guiding steps here. Darks, bias and flats skip this stage."),
                "Checked between exposures. Only triggers can go here.",
                WithDomeMode ? "Runs when the dome closes, at dawn, or when every target is complete. The planner does not close the dome." : safety ? "Runs on clouds, rain, dawn, or when every target is complete." : "Runs when every target is done or the last target's time window has ended, then the run stops."
            };
            for (var n = 1; n <= 4; n++) {
                var view = Stages[n - 1];
                var kind = (StageKind)n;
                view.Title = titles[n - 1];
                view.Hint = hints[n - 1];
                if (c == null) {
                    view.Lines = Array.Empty<StageLine>();
                    view.SwitchedOff = false;
                    view.EmptyText = "No Observatory Planner workflow is loaded. Use \"Load a default workflow…\" in ⓘ Info.";
                    view.Warnings = Array.Empty<string>();
                    continue;
                }
                var entries = WorkflowLibrary.Describe(c.Stage(kind));
                view.SwitchedOff = c.Stage(kind)?.Status == SequenceEntityStatus.DISABLED;
                view.Lines = entries.Select((e, i) => new StageLine(i + 1, e.Category, e.Name, e.Summary, e.Disabled)).ToList();
                view.EmptyText = entries.Count == 0
                    ? kind == StageKind.TargetStart && Options.Stage2Handler == Stage2Handler.Planner
                        ? "No instructions. The planner moves to the target and starts guiding from the target's settings."
                        : $"No {(kind == StageKind.Triggers ? "triggers" : "instructions")}. This stage does nothing."
                    : null;
                view.Warnings = WarningsFor(kind, entries, view.SwitchedOff);
            }
            UpdateRotateWarning();
            RaisePropertyChanged(nameof(TabHasWarnings));
        }
    }
}
