using NINA.Core.Enum;
using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Equipment.Interfaces;
using NINA.ObservatoryPlanner.Core;
using NINA.Sequencer;
using NINA.Sequencer.Container;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.SequenceItem.Dome;
using NINA.Sequencer.SequenceItem.Imaging;
using NINA.Sequencer.SequenceItem.Platesolving;
using NINA.Sequencer.SequenceItem.Telescope;
using NINA.Sequencer.Trigger;
using NINA.Sequencer.Utility;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NINA.ObservatoryPlanner.Nina {

    /// <summary>
    /// An instruction failed and its error behaviour ("Skip to end of sequence instructions" or "Abort") stopped NINA's
    /// sequence, which also stops the planner block.
    /// </summary>
    internal sealed record ErrorStop(string Where, string Item, InstructionErrorBehavior Behavior, bool InEnd) {
        public string BehaviorText => Behavior == InstructionErrorBehavior.AbortOnError ? "Abort sequence" : "Skip to end of sequence instructions";
    }

    /// <summary>The engine's view of the observatory, implemented with NINA's own sequencer instructions.</summary>
    internal class NinaPlannerHardware : IPlannerHardware {
        public static readonly string[] Devices = { "Safety Monitor", "Switch", "Dome", "Weather", "Camera", "Filter Wheel", "Focuser", "Rotator", "Mount", "Guider", "Flat Panel" };

        private readonly ObservatoryPlannerContainer container;
        private readonly PlannerService planner;
        private readonly IProgress<ApplicationStatus> progress;
        private InstructionFactory F => planner.Factory;

        public NinaPlannerHardware(ObservatoryPlannerContainer container, PlannerService planner, IProgress<ApplicationStatus> progress) {
            this.container = container;
            this.planner = planner;
            this.progress = progress;
        }

        // a step the planner runs outside the sequence (connect, between-target steps); between-target steps are never paused
        private volatile ISequenceItem standalone;
        private volatile bool standaloneProtected;
        private volatile PlannerImagingRun imagingRun;

        private async Task RunStandalone(ISequenceItem item, CancellationToken token, bool protect = false) {
            standalone = item;
            standaloneProtected = protect;
            using var announce = Announce(item, null);
            try {
                await item.Run(progress, token);
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                throw;
            } catch (Exception ex) {
                Logger.Error($"Observatory Planner: {item.Name} failed", ex);
                planner.Log.Info($"{item.Name} failed: {ex.Message}");
            } finally {
                standalone = null;
                standaloneProtected = false;
            }
        }

        /// <summary>While an instruction under <paramref name="root"/> runs, the panel says what it is doing (the stage pills above show the stage).</summary>
        private IDisposable Announce(ISequenceEntity root, string target) {
            var watched = new List<(System.ComponentModel.INotifyPropertyChanged Item, System.ComponentModel.PropertyChangedEventHandler Handler)>();
            void Watch(ISequenceEntity entity) {
                if (entity is not System.ComponentModel.INotifyPropertyChanged notify) { return; }
                System.ComponentModel.PropertyChangedEventHandler handler = (s, e) => {
                    if (e.PropertyName != nameof(ISequenceEntity.Status) || entity.Status != SequenceEntityStatus.RUNNING) { return; }
                    if (entity is ISequenceContainer || entity is TakeExposure) { return; }
                    var text = planner.StatusText ?? "";
                    if (text.StartsWith("Pausing") || text.StartsWith("Stopping")) { return; }
                    planner.SetStatus(StepWording.Describe(entity.GetType().Name, entity.Name, target));
                };
                notify.PropertyChanged += handler;
                watched.Add((notify, handler));
            }
            try {
                if (root is ISequenceContainer c) { foreach (var d in Descendants(c)) { Watch(d); } } else { Watch(root); }
            } catch (Exception ex) { Logger.Error(ex); }
            return new Release(() => { foreach (var (item, handler) in watched) { item.PropertyChanged -= handler; } });
        }

        private sealed class Release : IDisposable {
            private readonly Action action;
            public Release(Action action) { this.action = action; }
            public void Dispose() => action();
        }

        private IEnumerable<ISequenceItem> RunningItems() {
            try {
                return ItemUtility.GetRootContainer(container)?.GetCurrentRunningItems() ?? (IEnumerable<ISequenceItem>)Array.Empty<ISequenceItem>();
            } catch (Exception) { return Array.Empty<ISequenceItem>(); }
        }

        private IEnumerable<ISequenceTrigger> RunningTriggers() =>
            imagingRun?.GetTriggersSnapshot().Where(t => t.Status == SequenceEntityStatus.RUNNING) ?? Enumerable.Empty<ISequenceTrigger>();

        public object CurrentStep() =>
            (object)standalone ?? (object)RunningTriggers().FirstOrDefault() ?? RunningItems().FirstOrDefault(i => i is not TakeExposure && i is not ISequenceContainer);

        /// <summary>A meridian flip (NINA's or a plugin's flip trigger), the dome shutter, park, or a between-targets step.</summary>
        public bool InProtectedStep() =>
            (standalone != null && standaloneProtected)
            || RunningTriggers().Any(t => t.GetType().Name.Contains("MeridianFlip"))
            || RunningItems().Any(i => i is ParkScope || i is OpenDomeShutter || i is CloseDomeShutter);

        public int FinishedSteps(StageKind kind) {
            var stage = container.Stage(kind);
            if (stage == null) { return 0; }
            var done = 0;
            foreach (var item in stage.GetItemsSnapshot()) {
                if (item.Status is SequenceEntityStatus.CREATED or SequenceEntityStatus.RUNNING) { break; }
                done++;
            }
            return done;
        }

        public bool ImagingStarted(PlannerTarget target) => planner.ImagingTargetId == target.Id;

        public Task<KeptDevicesCheck> ReconnectKeptDevices(CancellationToken token) =>
            planner.ReconnectKeptDevices((device, t) => RunStandalone(F.Connect(device), t), token);

        public async Task ConnectKeptDevices(CancellationToken token) {
            foreach (var device in Devices.Where(planner.Options.Keeps)) {
                await RunStandalone(F.Connect(device), token);
            }
        }

        /// <summary>Set when an instruction's error behaviour stopped NINA's sequence during this run.</summary>
        public ErrorStop ErrorStop { get; private set; }

        public Task RunStage(StageKind kind, CancellationToken token) => ContinueStage(kind, 0, token);

        /// <summary>Runs the stage; its first <paramref name="done"/> steps ran before a pause and are marked finished.</summary>
        public async Task ContinueStage(StageKind kind, int done, CancellationToken token) {
            var stage = container.Stage(kind);
            if (stage == null || kind == StageKind.Triggers) { return; }
            // Run with dome: the observatory runs the dome, so Open and Close Dome Shutter in this stage are switched off (and stay off)
            if (!planner.Options.PlannerHandlesDome) {
                var domeOff = await Ui.Run(() => DomeSteps.SwitchOff(stage));
                if (domeOff.Count > 0) { planner.Log.Info($"{PlannerStageContainer.Title(kind)}: Run with dome, the observatory runs the dome: {string.Join(", ", domeOff)} switched off"); }
            }
            await Ui.Run(() => {
                stage.ResetAll();
                foreach (var item in stage.GetItemsSnapshot().Take(done).Where(i => i.Status == SequenceEntityStatus.CREATED)) { item.Status = SequenceEntityStatus.FINISHED; }
            });
            // NINA's container skips switched-off stages and instructions; the log says what it will leave out
            var off = stage.Status == SequenceEntityStatus.DISABLED ? new List<string> { "the whole stage" }
                : Descendants(stage).Where(i => i.Status == SequenceEntityStatus.DISABLED).Select(i => i.Name).ToList();
            if (off.Count > 0) { planner.Log.Info($"{PlannerStageContainer.Title(kind)}: switched off in the Advanced Sequencer, so it does not run: {string.Join(", ", off)}"); }
            if (kind == StageKind.End) {
                planner.SetEndProblems(null);
                planner.OnEndStarting();
                await Ui.Run(() => planner.SkipRoofIfMountUnknown(stage));
            }
            if (kind == StageKind.Begin) { planner.OnBeginStarting(); }
            using var parkGuard = kind == StageKind.End ? new ParkGuard(stage, planner) : null;
            using var announce = Announce(stage, null);
            try {
                await stage.Run(progress, token);
            } finally {
                NoteErrorStop(stage, PlannerStageContainer.Title(kind), kind == StageKind.End, token);
                if (kind == StageKind.End) {
                    ReportEnd(stage);
                    if (Descendants(stage).Any(i => i.Status != SequenceEntityStatus.DISABLED
                            && (i.GetType().Name == "DisconnectAllEquipment" || InstructionFactory.DeviceOf(i) == "Guider" && i is not NINA.Sequencer.SequenceItem.Connect.ConnectEquipment))
                        && planner.Closer != null) {
                        try { await planner.Closer.OnEndFinished(); } catch (Exception ex) { Logger.Error(ex); }
                    }
                }
            }
        }

        internal static IEnumerable<ISequenceItem> Descendants(ISequenceContainer c) {
            foreach (var item in c.GetItemsSnapshot()) {
                yield return item;
                if (item is ISequenceContainer sub) { foreach (var d in Descendants(sub)) { yield return d; } }
            }
            foreach (var trigger in (c as ITriggerable)?.GetTriggersSnapshot().OfType<SequenceTrigger>() ?? Enumerable.Empty<SequenceTrigger>()) {
                if (trigger.TriggerRunner != null) { foreach (var d in Descendants(trigger.TriggerRunner)) { yield return d; } }
            }
        }

        /// <summary>After NINA's sequence was cancelled: remembers the failed instruction whose error behaviour did it, if any.</summary>
        private void NoteErrorStop(ISequenceContainer c, string where, bool inEnd, CancellationToken token) {
            if (!token.IsCancellationRequested || ErrorStop != null) { return; }
            ErrorStop = FindErrorStop(c, where, inEnd);
        }

        /// <summary>The failed instruction in <paramref name="c"/> whose error behaviour stops NINA's whole sequence, or null.</summary>
        internal static ErrorStop FindErrorStop(ISequenceContainer c, string where, bool inEnd) {
            var failed = Descendants(c).FirstOrDefault(i => i.Status == SequenceEntityStatus.FAILED
                && i.ErrorBehavior is InstructionErrorBehavior.SkipToSequenceEndInstructions or InstructionErrorBehavior.AbortOnError);
            return failed == null ? null : new ErrorStop(where, failed.Name, failed.ErrorBehavior, inEnd);
        }

        /// <summary>Failed 4 End steps are shown in the panel: a failed power-off or warm-up needs a look.</summary>
        private void ReportEnd(PlannerStageContainer stage) {
            var failed = Descendants(stage).Where(i => i.Status == SequenceEntityStatus.FAILED && i is not ISequenceContainer).Select(i => i.Name).ToList();
            if (failed.Count == 0) { return; }
            var text = $"4 End: {failed.Count} step{(failed.Count == 1 ? "" : "s")} failed: {string.Join(", ", failed)}. Check the equipment; NINA's log has the details.";
            planner.Log.Info(text);
            planner.AddEndProblem(text);
        }

        private ISequenceItem GapItem(GapStep step) => step switch {
            GapStep.StopGuiding => F.StopGuiding(),
            GapStep.StopTracking => F.SetTracking(TrackingMode.Stopped),
            GapStep.Park => F.Park(),
            GapStep.FindHome => F.FindHome(),
            GapStep.CloseDome => F.CloseDome(),
            GapStep.OpenDome => F.OpenDome(),
            _ => F.Unpark()
        };

        /// <summary>The steps without the dome ones when the observatory runs the dome (Run with dome).</summary>
        private IReadOnlyList<GapStep> ForMyDome(IReadOnlyList<GapStep> steps) => planner.Options.PlannerHandlesDome ? steps : DomeSafety.WithoutDomeSteps(steps);

        public Task RunGapSteps(IReadOnlyList<GapStep> steps, CancellationToken token) =>
            RunWeatherSteps("Between targets", ForMyDome(steps), new HashSet<GapStep>(), token);

        public Task<bool> ResumeAfterGap(IReadOnlyList<GapStep> steps, CancellationToken token) =>
            RunWeatherSteps("Between targets", ForMyDome(steps), new HashSet<GapStep> { GapStep.OpenDome, GapStep.Unpark }, token);

        private bool DomeConnected() => planner.Nina.Dome.GetInfo()?.Connected == true;

        /// <summary>Runs the steps; false when one of <paramref name="mustWork"/> failed. The dome is not closed after a failed park.</summary>
        private Task<bool> RunWeatherSteps(string what, IEnumerable<GapStep> steps, ISet<GapStep> mustWork, CancellationToken token) =>
            ShutdownSteps.Run(what, steps, mustWork, async step => {
                var item = GapItem(step);
                await RunStandalone(item, token, protect: true);
                return item.Status == SequenceEntityStatus.FINISHED;
            }, planner.ParkFailedNow, failed => { if (failed) { planner.NoteParkFailed(); } else { planner.NoteParked(); } },
            planner.Log.Info, () => planner.RoofMustStayOpen(what));

        public bool MountPositionUnknown => planner.MountPositionUnknownNow();

        public async Task<bool> RecoverMount(CancellationToken token) {
            var recovery = new MountRecovery(
                async t => { await RunStandalone(F.Connect("Mount"), t, protect: true); return planner.Nina.Telescope.GetInfo()?.Connected == true; },
                t => GssAutoHome.Run(t),
                async t => {
                    if (planner.Nina.Telescope.GetInfo()?.AtPark == true) { await RunStandalone(F.Unpark(), t, protect: true); }
                    return planner.Nina.Telescope.GetInfo()?.AtPark != true;
                },
                (d, t) => Task.Delay(d, t), m => planner.Log.Info(m),
                async t => {
                    var exe = AscomDriverProgram.ExeFor(planner.Nina.Profile.ActiveProfile.TelescopeSettings.Id);
                    if (exe == null) { return false; } // a driver inside NINA, or an Alpaca mount: nothing to restart
                    return await AscomDriverProgram.Close(exe, TimeSpan.FromSeconds(15), t);
                });
            var ok = await recovery.Run(planner.Options.MountRecoveryTries, token);
            planner.MountPositionUnknown = !ok;
            if (!ok) { planner.AddEndProblem(PlannerEngine.RecoveryFailed); }
            return ok;
        }

        public Task<bool> CloseUp(CancellationToken token) {
            // RoofMustStayOpen notes (and logs) why the dome stays open, so it is only asked when the planner would close the dome
            var steps = DomeSafety.CloseUpSteps(planner.Options.PlannerHandlesDome, DomeConnected(),
                roofMustStayOpen: planner.Options.PlannerHandlesDome && DomeConnected() && planner.RoofMustStayOpen("Closing up for the weather"));
            return RunWeatherSteps("Closing up for the weather", steps, new HashSet<GapStep> { GapStep.Park, GapStep.CloseDome }, token);
        }

        public Task<bool> Reopen(CancellationToken token) {
            planner.OnBeginStarting(); // autofocus before the first frame, as after 1 Begin
            var steps = DomeSafety.ReopenSteps(planner.Options.PlannerHandlesDome, DomeConnected());
            return RunWeatherSteps("Opening up after the weather", steps, new HashSet<GapStep> { GapStep.OpenDome, GapStep.Unpark }, token);
        }

        /// <summary>Devices imaging needs, as named by Connect Equipment, with whether the profile has one set up.</summary>
        private IEnumerable<(string Device, bool Configured, Func<bool> Connected)> ImagingDevices() {
            var p = planner.Nina.Profile.ActiveProfile;
            static bool Set(string id) => !string.IsNullOrWhiteSpace(id) && id != "No_Device";
            yield return ("Camera", Set(p.CameraSettings.Id), () => planner.Nina.Camera.GetInfo()?.Connected == true);
            yield return ("Mount", Set(p.TelescopeSettings.Id), () => planner.Nina.Telescope.GetInfo()?.Connected == true);
            yield return ("Filter Wheel", Set(p.FilterWheelSettings.Id), () => planner.Nina.FilterWheel.GetInfo()?.Connected == true);
            yield return ("Focuser", Set(p.FocuserSettings.Id), () => planner.Nina.Focuser.GetInfo()?.Connected == true);
            yield return ("Guider", Set(p.GuiderSettings.GuiderName) && p.GuiderSettings.GuiderName != "No_Guider", () => planner.Nina.Guider.GetInfo()?.Connected == true);
            yield return ("Rotator", Set(p.RotatorSettings.Id), () => planner.Nina.Rotator.GetInfo()?.Connected == true);
            yield return ("Flat Panel", Set(p.FlatDeviceSettings.Id), () => planner.Nina.FlatDevice.GetInfo()?.Connected == true);
        }

        public async Task<IReadOnlyList<string>> CheckConnections(CancellationToken token) {
            var missing = new List<string>();
            foreach (var (device, configured, connected) in ImagingDevices()) {
                if (!configured || connected()) { continue; }
                planner.Log.Info($"Resume: {device} is not connected; trying to connect it");
                await RunStandalone(F.Connect(device), token);
                if (!connected()) { missing.Add(device); planner.Log.Info($"Resume: {device} could not be connected"); }
            }
            return missing;
        }

        public (double RaHours, double DecDeg)? MountPosition() {
            try {
                var info = planner.Nina.Telescope.GetInfo();
                if (info?.Connected != true || info.Coordinates == null) { return null; }
                var c = info.Coordinates.Transform(NINA.Astrometry.Epoch.J2000);
                return (c.RA, c.Dec);
            } catch (Exception) { return null; }
        }

        public async Task StopGuiding(CancellationToken token) {
            if (planner.Nina.Guider.GetInfo()?.Connected == true) { await RunStandalone(F.StopGuiding(), token); }
        }

        private bool RotatorConnected() {
            try { return planner.Nina.Rotator.GetInfo()?.Connected == true; } catch (Exception) { return false; }
        }

        /// <summary>
        /// The instructions that move to the target, from its "When target starts" setting, and turn the camera to its angle
        /// (before guiding starts, as the stage's move step): Center and Rotate when centering with a rotator, otherwise
        /// the planner's own rotate step. Without a rotator the rotation is left out (and logged).
        /// </summary>
        private System.Collections.Generic.List<ISequenceItem> MoveItems(PlannerTarget t) {
            var items = new System.Collections.Generic.List<ISequenceItem>();
            var rotate = t.Rotate && RotatorConnected();
            if (t.Rotate && !rotate) { planner.Log.Info($"{t.Name}: rotation to {t.PositionAngle:0.#}° skipped: no rotator is connected"); }
            switch (t.OnStart) {
                case OnStartAction.SlewAndCenter:
                    items.Add(rotate ? F.CenterAndRotate(t.PositionAngle) : F.Center());
                    break;
                case OnStartAction.SlewOnly:
                    items.Add(F.SlewToTarget());
                    if (rotate) { items.Add(new PlannerRotate(planner.Nina.Rotator, planner.Log, t.PositionAngle)); }
                    break;
                default:
                    if (rotate) { items.Add(new PlannerRotate(planner.Nina.Rotator, planner.Log, t.PositionAngle)); }
                    break;
            }
            return items;
        }

        public async Task<int> RunTarget(PlannerTarget target, Func<PlannerExposure, bool> canStartFrame, CancellationToken token) {
            planner.ImagingTargetId = null;
            var dso = F.TargetContainer(target);

            // 2 Start of target, adapted to this target. Handled by the planner (⚙ Options › Run mode): the target's own settings
            // give the move and the guiding, and the stage's Slew/Center and Start Guiding steps are left out. Handled by the Advanced
            // Sequencer: the stage runs as it was built. A switched-off stage or instruction is left out, as NINA would skip it, and
            // a calibration target (darks, bias, flats) leaves out the whole stage.
            var byPlanner = planner.Options.Stage2Handler == Stage2Handler.Planner;
            var calibration = target.IsCalibrationOnly;
            var stage = container.Stage(StageKind.TargetStart);
            var stageOff = stage != null && stage.Status == SequenceEntityStatus.DISABLED;
            var skip = calibration || stageOff;
            var stageItems = stage?.Items.ToList() ?? new List<ISequenceItem>();
            // a flat panel cover closed by 4 End (or flats) is opened first: slewing, plate solving and light frames need the sky
            dso.Add(new PlannerOpenPanel(planner.Nina.FlatDevice, planner.Log));
            var moved = false;
            var added = new List<string>();
            var left = new List<string>();
            var replaced = new List<string>();
            foreach (var item in stageItems) {
                if (skip) { left.Add(item.Name); continue; }
                var typeName = item.GetType().Name;
                if (byPlanner && StageChecks.IsGuiding(typeName)) { replaced.Add(item.Name); continue; }
                if (byPlanner && StageChecks.IsMove(typeName)) {
                    replaced.Add(item.Name);
                    if (!moved) {
                        foreach (var move in MoveItems(target)) { move.Attempts = item.Attempts; move.ErrorBehavior = item.ErrorBehavior; dso.Add(move); added.Add(move.Name); }
                        moved = true;
                    }
                    continue;
                }
                if (item.Status == SequenceEntityStatus.DISABLED) { left.Add(item.Name); continue; }
                if (!planner.Options.PlannerHandlesDome && DomeSteps.IsOpenClose(item)) { left.Add(item.Name); continue; }
                dso.Add((ISequenceItem)item.Clone());
                added.Add(item.Name);
            }
            if (byPlanner && !skip) {
                if (!moved) {
                    var moves = MoveItems(target);
                    for (var i = 0; i < moves.Count; i++) { dso.InsertIntoSequenceBlocks(1 + i, moves[i]); added.Add(moves[i].Name); }
                }
                if (!target.GuideOnStart) { /* guiding is off for this target */ }
                else if (planner.Nina.Guider.GetInfo()?.Connected != true) { planner.Log.Info($"{target.Name}: guiding skipped: no guider is connected"); }
                else { var guide = F.StartGuiding(forceCalibration: true); dso.Add(guide); added.Add(guide.Name); }
            }
            var how = calibration ? "calibration target: stages 2 and 3 skipped (no slew, no guiding)"
                : stageOff ? "the stage is switched off: nothing runs"
                : byPlanner ? $"handled by the planner; when the target starts: {target.OnStart}, guiding: {(target.GuideOnStart ? "on" : "off")}"
                : "handled by the Advanced Sequencer";
            planner.Log.Info($"{target.Name}: 2 Start of target, {how}"
                + $"; steps: {(added.Count == 0 ? "none" : string.Join(", ", added))}"
                + (replaced.Count == 0 ? "" : $"; replaced by the planner's own: {string.Join(", ", replaced)}")
                + (left.Count == 0 ? "" : $"; left out: {string.Join(", ", left)}"));
            return await RunImaging(dso, target, canStartFrame, token);
        }

        /// <summary>
        /// Resume on the same target, mount where it was: no slew or centering, just tracking on and guiding restarted.
        /// Handled by the planner, guiding follows the target's setting; a calibration target neither tracks nor guides.
        /// </summary>
        public async Task<int> ResumeTarget(PlannerTarget target, Func<PlannerExposure, bool> canStartFrame, CancellationToken token) {
            planner.ImagingTargetId = null;
            var dso = F.TargetContainer(target);
            dso.Add(new PlannerOpenPanel(planner.Nina.FlatDevice, planner.Log));
            if (!target.IsCalibrationOnly) {
                dso.Add(F.SetTracking(TrackingMode.Sidereal));
                var guide = planner.Options.Stage2Handler != Stage2Handler.Planner || target.GuideOnStart;
                if (guide && planner.Nina.Guider.GetInfo()?.Connected == true) { dso.Add(F.StartGuiding(forceCalibration: false)); }
            }
            return await RunImaging(dso, target, canStartFrame, token);
        }

        private async Task<int> RunImaging(NINA.Sequencer.Container.DeepSkyObjectContainer dso, PlannerTarget target, Func<PlannerExposure, bool> canStartFrame, CancellationToken token) {
            if (target.DelayFirst > 0) { dso.Add(F.WaitSeconds(target.DelayFirst)); }

            var run = new PlannerImagingRun(planner, target, canStartFrame);
            imagingRun = run;
            var triggerStage = container.Stage(StageKind.Triggers);
            if (target.IsCalibrationOnly) {
                planner.Log.Info($"{target.Name}: 3 While imaging skipped: calibration target, no triggers");
            } else if (triggerStage != null && triggerStage.Status == SequenceEntityStatus.DISABLED) {
                planner.Log.Info($"{target.Name}: 3 While imaging is switched off: no triggers");
            } else {
                foreach (var trigger in triggerStage?.Triggers.ToList() ?? new List<ISequenceTrigger>()) {
                    if (trigger.Status == SequenceEntityStatus.DISABLED) { planner.Log.Info($"{target.Name}: trigger {trigger.Name} is switched off"); continue; }
                    run.Add((ISequenceTrigger)trigger.Clone());
                }
            }
            dso.Add(run);

            planner.TakeGuideStarGaveUp();
            await Ui.Run(() => container.Add(dso));
            using var announce = Announce(dso, target.Name);
            try {
                await dso.Run(progress, token);
            } finally {
                NoteErrorStop(dso, $"{target.Name} (2 Start of target or imaging)", inEnd: false, token);
                imagingRun = null;
                await Ui.Run(() => container.Remove(dso));
            }
            if (planner.TakeGuideStarGaveUp()) { throw new GuideStarLostException(target.Name); }
            return run.FramesTaken;
        }
    }

    /// <summary>"Safe" as the run mode says: the safety monitor, or with Run with dome the dome shutter being open.</summary>
    internal class NinaSafetySource : ISafetySource {
        private readonly NinaServices nina;
        private readonly PlannerOptions options;
        public NinaSafetySource(NinaServices nina, PlannerOptions options) { this.nina = nina; this.options = options; }

        public SafetyState Read() {
            if (options.RunMode == RunMode.WithDome) {
                var dome = nina.Dome.GetInfo();
                return DomeSafety.Read(dome?.Connected == true, ShutterOf(dome));
            }
            var info = nina.SafetyMonitor.GetInfo();
            return new SafetyState(info?.Connected == true, info?.IsSafe == true);
        }

        /// <summary>NINA's shutter state as the planner's own.</summary>
        public static DomeShutter ShutterOf(NINA.Equipment.Equipment.MyDome.DomeInfo dome) => dome == null ? DomeShutter.None : dome.ShutterStatus switch {
            ShutterState.ShutterOpen => DomeShutter.Open,
            ShutterState.ShutterClosed => DomeShutter.Closed,
            ShutterState.ShutterOpening => DomeShutter.Opening,
            ShutterState.ShutterClosing => DomeShutter.Closing,
            ShutterState.ShutterError => DomeShutter.Error,
            _ => DomeShutter.None
        };
    }

    /// <summary>
    /// While 4 End runs: when a Park Scope step fails, the Close Dome Shutter steps still to run are skipped, because the mount
    /// may not be clear of the roof. A Park Scope that works clears the failure again.
    /// </summary>
    internal sealed class ParkGuard : IDisposable {
        private readonly ISequenceContainer stage;
        private readonly PlannerService planner;
        private readonly List<(ParkScope Park, System.ComponentModel.PropertyChangedEventHandler Handler)> watched = new();

        public ParkGuard(ISequenceContainer stage, PlannerService planner) {
            this.stage = stage;
            this.planner = planner;
            foreach (var park in NinaPlannerHardware.Descendants(stage).OfType<ParkScope>()) {
                System.ComponentModel.PropertyChangedEventHandler handler = (_, e) => OnChanged(park, e.PropertyName);
                park.PropertyChanged += handler;
                watched.Add((park, handler));
            }
        }

        private void OnChanged(ParkScope park, string property) {
            if (property != nameof(ISequenceItem.Status)) { return; }
            if (park.Status == SequenceEntityStatus.FINISHED) { planner.NoteParked(); return; }
            if (park.Status != SequenceEntityStatus.FAILED) { return; }
            planner.NoteParkFailed();
            planner.Log.Info("4 End: Park Scope failed; Close Dome Shutter is skipped, the mount may not be clear of the roof");
            planner.SkipRoofIfParkFailed(stage);
        }

        public void Dispose() {
            foreach (var (park, handler) in watched) { park.PropertyChanged -= handler; }
            watched.Clear();
        }
    }

    /// <summary>Run with dome: the observatory runs the dome, so the stages' Open and Close Dome Shutter steps are switched off.</summary>
    internal static class DomeSteps {
        public static bool IsOpenClose(ISequenceItem item) => item is OpenDomeShutter or CloseDomeShutter;

        /// <summary>Switches off every Open/Close Dome Shutter in the container; returns the names switched off (empty when none was on).</summary>
        public static List<string> SwitchOff(ISequenceContainer container) {
            var off = new List<string>();
            foreach (var item in NinaPlannerHardware.Descendants(container).Where(IsOpenClose).ToList()) {
                if (item.Status == SequenceEntityStatus.DISABLED) { continue; }
                item.Status = SequenceEntityStatus.DISABLED;
                off.Add(item.Name);
            }
            return off;
        }

        /// <summary>Switches them on again (the planner runs the dome again); returns the names switched on.</summary>
        public static List<string> SwitchOn(ISequenceContainer container) {
            var on = new List<string>();
            foreach (var item in NinaPlannerHardware.Descendants(container).Where(IsOpenClose).ToList()) {
                if (item.Status != SequenceEntityStatus.DISABLED) { continue; }
                item.Status = SequenceEntityStatus.CREATED;
                on.Add(item.Name);
            }
            return on;
        }
    }
}
