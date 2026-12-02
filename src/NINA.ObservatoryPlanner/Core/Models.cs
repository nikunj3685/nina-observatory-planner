using Newtonsoft.Json;
using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;

namespace NINA.ObservatoryPlanner.Core {

    public enum OnStartAction { SlewAndCenter, SlewOnly, DoNotMove }

    /// <summary>Who handles the move and the guiding at the start of each target.</summary>
    public enum Stage2Handler {
        /// <summary>The planner, from each target's own settings; stage 2's own Slew/Center and Start Guiding steps are left out.</summary>
        Planner,
        /// <summary>Stage 2 of the Advanced Sequencer runs as it was built; the planner adds no move or guiding.</summary>
        AdvancedSequencer
    }
    public enum ConstraintBy { Altitude, Time }
    public enum ExposureOrder { RotateThroughFilters, FinishEachRowFirst }
    /// <summary>
    /// WithSafety: the safety monitor decides, the planner opens and closes the dome. WithoutSafety (shown as "Manual"): one run, nothing watches
    /// the weather. WithDome: the dome shutter decides (a hosted observatory where the host runs the dome); the planner never opens or closes it.
    /// </summary>
    public enum RunMode { WithSafety, WithoutSafety, WithDome }
    public enum GapMountAction { KeepTracking, StopTrackingAndPark, StopTrackingAndFindHome }
    /// <summary>Twilight limits, as NINA's Dawn / Nautical Dawn / Civil Dawn / Sunrise times (and the matching dusk).</summary>
    public enum SunLimit { AstronomicalDawn, NauticalDawn, CivilDawn, Sunrise }

    public static class SunLimits {
        /// <summary>Sun altitude of the limit in degrees: −18, −12, −6, or −0.833 (the sun's upper edge at the horizon, with refraction).</summary>
        public static double Altitude(SunLimit limit) => limit switch {
            SunLimit.AstronomicalDawn => -18,
            SunLimit.NauticalDawn => -12,
            SunLimit.CivilDawn => -6,
            _ => -0.833
        };
    }

    /// <summary>What happens when it turns unsafe during the night (with a safety monitor).</summary>
    public enum UnsafeAction {
        /// <summary>4 End: the full shutdown (warm the camera, power off).</summary>
        RunEnd,
        /// <summary>Stop guiding, park, close the dome; power, connections and camera cooling stay on until safe again.</summary>
        CloseUpAndWait
    }
    /// <summary>
    /// The image type of an exposure row. DarkFlat is no longer offered (NINA 3 saves dark flats as DARK); it is only kept so
    /// lists saved with it still load, and such rows become Dark.
    /// </summary>
    public enum ExposureType { Light, Dark, Bias, Flat, DarkFlat }

    public abstract class Observable : INotifyPropertyChanged {
        public event PropertyChangedEventHandler PropertyChanged;

        protected bool Set<T>(ref T field, T value, [CallerMemberName] string name = null) {
            if (Equals(field, value)) { return false; }
            field = value;
            Raise(name);
            return true;
        }

        protected void Raise([CallerMemberName] string name = null) {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>"Start at" / "End at" of a target: by altitude or by clock time (local time of day).</summary>
    [JsonObject(MemberSerialization.OptIn)]
    public class TimeConstraint : Observable {
        private bool enabled;
        private ConstraintBy by = ConstraintBy.Time; // as in SGP, a new constraint is time-locked
        private double altitude = 30;
        private TimeSpan time = new TimeSpan(22, 0, 0);

        [JsonProperty] public bool Enabled { get => enabled; set => Set(ref enabled, value); }
        [JsonProperty] public ConstraintBy By { get => by; set => Set(ref by, value); }
        [JsonProperty] public double Altitude { get => altitude; set => Set(ref altitude, value); }
        [JsonProperty] public TimeSpan Time { get => time; set => Set(ref time, value); }
        /// <summary>
        /// Which side of the meridian the altitude is on: true = the target is rising (before the meridian), false = setting. Set from the
        /// clock time when that is typed, so an end time before the meridian stays before the meridian when the altitude is locked instead.
        /// Null (lists saved before 1.2.1): a start is the rising side and an end is the setting side.
        /// </summary>
        [JsonProperty] public bool? Rising { get => rising; set => Set(ref rising, value); }
        private bool? rising;

        public TimeConstraint Clone() => new TimeConstraint { Enabled = Enabled, By = By, Altitude = Altitude, Time = Time, Rising = Rising };
    }

    /// <summary>One exposure row of a target (SGP "event").</summary>
    [JsonObject(MemberSerialization.OptIn)]
    public class PlannerExposure : Observable {
        private bool enabled = true;
        private string filter = "L";
        private double exposureTime = 120;
        private ExposureType type = ExposureType.Light;
        private string binning = "1x1";
        private int count = 10;
        private int done;
        private bool isActive;

        [JsonProperty] public Guid Id { get; set; } = Guid.NewGuid();
        [JsonProperty] public bool Enabled { get => enabled; set => Set(ref enabled, value); }
        [JsonProperty] public string Filter { get => filter; set => Set(ref filter, value); }
        /// <summary>Seconds</summary>
        [JsonProperty] public double ExposureTime { get => exposureTime; set => Set(ref exposureTime, Math.Max(0, value)); }
        // Gain is not set per row: frames use the camera's gain (NINA's camera settings or the driver default).
        // Lists saved before 1.1 have a "Gain" value, which is ignored when they are read.
        [JsonProperty] public ExposureType Type { get => type; set => Set(ref type, value == ExposureType.DarkFlat ? ExposureType.Dark : value); }
        [JsonProperty] public string Binning { get => binning; set => Set(ref binning, string.IsNullOrWhiteSpace(value) ? "1x1" : value); }
        [JsonProperty] public int Count { get => count; set { if (Set(ref count, Math.Max(0, value))) { Raise(nameof(Remaining)); } } }
        [JsonProperty] public int Done { get => done; set { if (Set(ref done, Math.Max(0, value))) { Raise(nameof(Remaining)); } } }

        public int Remaining => Math.Max(0, Count - Done);

        /// <summary>True while this row is the one being imaged (the ▶ in the exposure list). Not saved.</summary>
        public bool IsActive { get => isActive; set => Set(ref isActive, value); }

        public PlannerExposure Clone(bool keepProgress) => new PlannerExposure {
            Enabled = Enabled, Filter = Filter, ExposureTime = ExposureTime, Type = Type, Binning = Binning, Count = Count, Done = keepProgress ? Done : 0
        };
    }

    [JsonObject(MemberSerialization.OptIn)]
    public class PlannerTarget : Observable {
        private bool enabled = true;
        private string name = "New target";
        private double raHours;
        private double decDegrees;
        private OnStartAction onStart = OnStartAction.SlewAndCenter;
        private bool guideOnStart = true;
        private bool rotate;
        private double positionAngle;
        private ExposureOrder order = ExposureOrder.FinishEachRowFirst;
        private double delayFirst;
        private double delayBetween;
        private ObservableCollection<PlannerExposure> exposures;

        public PlannerTarget() {
            Exposures = new ObservableCollection<PlannerExposure>();
        }

        [JsonProperty] public Guid Id { get; set; } = Guid.NewGuid();
        [JsonProperty] public bool Enabled { get => enabled; set => Set(ref enabled, value); }
        [JsonProperty] public string Name { get => name; set => Set(ref name, value); }
        /// <summary>J2000 right ascension in hours</summary>
        [JsonProperty] public double RaHours { get => raHours; set => Set(ref raHours, ((value % 24) + 24) % 24); }
        /// <summary>J2000 declination in degrees</summary>
        [JsonProperty] public double DecDegrees { get => decDegrees; set => Set(ref decDegrees, Math.Max(-90, Math.Min(90, value))); }
        [JsonProperty] public OnStartAction OnStart { get => onStart; set => Set(ref onStart, value); }
        /// <summary>Start guiding when the target starts (only when the planner handles stage 2; lists saved before this load as on).</summary>
        [JsonProperty] public bool GuideOnStart { get => guideOnStart; set => Set(ref guideOnStart, value); }
        [JsonProperty] public bool Rotate { get => rotate; set => Set(ref rotate, value); }
        [JsonProperty] public double PositionAngle { get => positionAngle; set => Set(ref positionAngle, ((value % 360) + 360) % 360); }
        [JsonProperty] public TimeConstraint Start { get; set; } = new TimeConstraint();
        [JsonProperty] public TimeConstraint End { get; set; } = new TimeConstraint();
        [JsonProperty] public ExposureOrder Order { get => order; set => Set(ref order, value); }
        /// <summary>Seconds to wait before the first exposure each time the target starts or resumes</summary>
        [JsonProperty] public double DelayFirst { get => delayFirst; set => Set(ref delayFirst, Math.Max(0, value)); }
        /// <summary>Seconds to wait between exposures</summary>
        [JsonProperty] public double DelayBetween { get => delayBetween; set => Set(ref delayBetween, Math.Max(0, value)); }

        [JsonProperty]
        public ObservableCollection<PlannerExposure> Exposures {
            get => exposures;
            set {
                if (exposures != null) {
                    exposures.CollectionChanged -= ExposuresChanged;
                    foreach (var e in exposures) { e.PropertyChanged -= ExposureChanged; }
                }
                exposures = value ?? new ObservableCollection<PlannerExposure>();
                exposures.CollectionChanged += ExposuresChanged;
                foreach (var e in exposures) { e.PropertyChanged += ExposureChanged; }
                RaiseProgress();
            }
        }

        public int TotalFrames => Exposures.Where(e => e.Enabled).Sum(e => e.Count);
        public int DoneFrames => Exposures.Where(e => e.Enabled).Sum(e => Math.Min(e.Done, e.Count));
        public bool IsComplete => TotalFrames > 0 && DoneFrames >= TotalFrames;
        /// <summary>
        /// At least one row is ticked and every ticked row is a dark, bias or flat: such a target needs no slew, guiding or imaging
        /// triggers, so stages 2 and 3 are skipped for it. Decided each time the target starts.
        /// </summary>
        public bool IsCalibrationOnly => Exposures.Any(e => e.Enabled) && Exposures.Where(e => e.Enabled).All(e => e.Type != ExposureType.Light);
        public double Percent => TotalFrames == 0 ? 0 : Math.Round(100.0 * DoneFrames / TotalFrames);
        /// <summary>Remaining imaging time in hours, including the delay between exposures.</summary>
        public double HoursRemaining => Exposures.Where(e => e.Enabled).Sum(e => e.Remaining * (e.ExposureTime + DelayBetween)) / 3600.0;

        private void ExposuresChanged(object sender, NotifyCollectionChangedEventArgs e) {
            if (e.OldItems != null) { foreach (PlannerExposure x in e.OldItems) { x.PropertyChanged -= ExposureChanged; } }
            if (e.NewItems != null) { foreach (PlannerExposure x in e.NewItems) { x.PropertyChanged += ExposureChanged; } }
            RaiseProgress();
        }

        private void ExposureChanged(object sender, PropertyChangedEventArgs e) => RaiseProgress();

        private void RaiseProgress() {
            Raise(nameof(TotalFrames)); Raise(nameof(DoneFrames)); Raise(nameof(IsComplete)); Raise(nameof(Percent)); Raise(nameof(HoursRemaining));
        }

        public PlannerTarget Clone(bool keepProgress) => new PlannerTarget {
            Enabled = Enabled, Name = Name, RaHours = RaHours, DecDegrees = DecDegrees, OnStart = OnStart, GuideOnStart = GuideOnStart, Rotate = Rotate,
            PositionAngle = PositionAngle, Start = Start.Clone(), End = End.Clone(), Order = Order, DelayFirst = DelayFirst,
            DelayBetween = DelayBetween, Exposures = new ObservableCollection<PlannerExposure>(Exposures.Select(e => e.Clone(keepProgress)))
        };
    }

    [JsonObject(MemberSerialization.OptIn)]
    public class TargetList {
        [JsonProperty] public string Name { get; set; } = "Untitled";
        [JsonProperty] public ObservableCollection<PlannerTarget> Targets { get; set; } = new ObservableCollection<PlannerTarget>();
    }

    /// <summary>The ⚙ Options of the planner.</summary>
    [JsonObject(MemberSerialization.OptIn)]
    public class PlannerOptions : Observable {
        private RunMode runMode = RunMode.WithSafety;
        private int gapMinutes = 30;
        private GapMountAction gapMount = GapMountAction.StopTrackingAndPark;
        private bool gapCloseDome;
        private double defaultDelayFirst;
        private double defaultDelayBetween;
        private ExposureOrder defaultOrder = ExposureOrder.FinishEachRowFirst;
        private bool confirmDeleteTarget = true;
        private bool confirmDeleteExposure = true;
        private bool nightLimitEnabled = true;
        private SunLimit nightLimit = SunLimit.CivilDawn;
        private SunLimit closeUpEnd = SunLimit.CivilDawn;
        private bool mountRecovery = true;
        private int mountRecoveryTries = 3;
        private bool closeRoofWhenRecoveryFails;
        private bool deviceRecovery = true;
        private int deviceRecoveryMinutes = 1;
        private int deviceMissingWarnMinutes = 15;
        private string workflowName;
        private int safeDelaySeconds;
        private bool autoStartOnLaunch;
        private bool autofocusAfterBegin = true;
        private Stage2Handler stage2Handler = Stage2Handler.Planner;
        private bool guideLostWatch = true;
        private int guideLostWaitSeconds = 60;
        private GuideLostAction guideLostAction = GuideLostAction.StopForNight;
        private bool guidingCheck;
        private double guidingLimitPixels = 1.0;
        private int guidingCheckWaitSeconds = 120;
        private bool closeGuiderAppOnDisconnect = true;
        private bool closeMountAppOnDisconnect = true;
        private UnsafeAction unsafeAction = UnsafeAction.RunEnd;
        private double closeUpMaxHours = 2;
        private double panelTextSize = 10;

        [JsonProperty] public RunMode RunMode { get => runMode; set => Set(ref runMode, value); }
        /// <summary>Devices connected at Run and never disconnected by the planner (NINA device names).</summary>
        [JsonProperty] public ObservableCollection<string> KeepConnected { get; set; } = new ObservableCollection<string> { "Safety Monitor", "Switch", "Dome" };
        [JsonProperty] public int GapMinutes { get => gapMinutes; set => Set(ref gapMinutes, Math.Max(1, value)); }
        [JsonProperty] public GapMountAction GapMount { get => gapMount; set => Set(ref gapMount, value); }
        /// <summary>Only used with <see cref="GapMountAction.StopTrackingAndPark"/>.</summary>
        [JsonProperty] public bool GapCloseDome { get => gapCloseDome; set => Set(ref gapCloseDome, value); }
        [JsonProperty] public double DefaultDelayFirst { get => defaultDelayFirst; set => Set(ref defaultDelayFirst, Math.Max(0, value)); }
        [JsonProperty] public double DefaultDelayBetween { get => defaultDelayBetween; set => Set(ref defaultDelayBetween, Math.Max(0, value)); }
        [JsonProperty] public ExposureOrder DefaultOrder { get => defaultOrder; set => Set(ref defaultOrder, value); }
        [JsonProperty] public bool ConfirmDeleteTarget { get => confirmDeleteTarget; set => Set(ref confirmDeleteTarget, value); }
        [JsonProperty] public bool ConfirmDeleteExposure { get => confirmDeleteExposure; set => Set(ref confirmDeleteExposure, value); }
        /// <summary>Targets are only imaged while the Sun is below <see cref="NightLimit"/> (off: the Sun is not considered).</summary>
        [JsonProperty] public bool NightLimitEnabled { get => nightLimitEnabled; set => Set(ref nightLimitEnabled, value); }
        [JsonProperty] public SunLimit NightLimit { get => nightLimit; set => Set(ref nightLimit, value); }
        /// <summary>Closed up for the weather: the night has ended (4 End runs) once the Sun rises above this in the morning.</summary>
        [JsonProperty] public SunLimit CloseUpEnd { get => closeUpEnd; set => Set(ref closeUpEnd, value); }
        /// <summary>GS Server only: if the mount is lost during 1 Begin, 2 Start of target or imaging, reconnect, AutoHome and continue.</summary>
        [JsonProperty] public bool MountRecovery { get => mountRecovery; set => Set(ref mountRecovery, value); }
        [JsonProperty] public int MountRecoveryTries { get => mountRecoveryTries; set => Set(ref mountRecoveryTries, Math.Max(1, Math.Min(10, value))); }
        /// <summary>When the mount position is unknown (recovery failed or not possible), close the dome/roof anyway when needed.</summary>
        [JsonProperty] public bool CloseRoofWhenRecoveryFails { get => closeRoofWhenRecoveryFails; set => Set(ref closeRoofWhenRecoveryFails, value); }
        /// <summary>
        /// While a run is going or paused: reconnect the devices that stay connected (safety monitor, switch, dome, weather)
        /// when they drop, e.g. when their Alpaca server stops answering for a while. Not done while the planner is stopped.
        /// </summary>
        [JsonProperty] public bool DeviceRecovery { get => deviceRecovery; set => Set(ref deviceRecovery, value); }
        /// <summary>How often a dropped device is tried again (minutes).</summary>
        [JsonProperty] public int DeviceRecoveryMinutes { get => deviceRecoveryMinutes; set => Set(ref deviceRecoveryMinutes, Math.Max(1, Math.Min(30, value))); }
        /// <summary>A warning is shown in the panel when a device is still not connected after this many minutes.</summary>
        [JsonProperty] public int DeviceMissingWarnMinutes { get => deviceMissingWarnMinutes; set => Set(ref deviceMissingWarnMinutes, Math.Max(1, Math.Min(240, value))); }

        /// <summary>With safety: once the monitor reports safe, wait this long (it must stay safe) before 1 Begin.</summary>
        [JsonProperty] public int SafeDelaySeconds { get => safeDelaySeconds; set => Set(ref safeDelaySeconds, Math.Max(0, value)); }
        /// <summary>Start Run forever / Run by itself when NINA starts (after the last workflow and target list are loaded).</summary>
        [JsonProperty] public bool AutoStartOnLaunch { get => autoStartOnLaunch; set => Set(ref autoStartOnLaunch, value); }
        /// <summary>After every 1 Begin (the equipment was off), autofocus before the first light frame.</summary>
        [JsonProperty] public bool AutofocusAfterBegin { get => autofocusAfterBegin; set => Set(ref autofocusAfterBegin, value); }
        /// <summary>Who moves to the target and starts guiding at the start of each target: the planner (from the target's settings) or stage 2.</summary>
        [JsonProperty] public Stage2Handler Stage2Handler { get => stage2Handler; set => Set(ref stage2Handler, value); }
        /// <summary>Watch the guider during light frames and act when the guide star is lost.</summary>
        [JsonProperty] public bool GuideLostWatch { get => guideLostWatch; set => Set(ref guideLostWatch, value); }
        /// <summary>How long to wait for the guider to find the star again, counted from when it was lost.</summary>
        [JsonProperty] public int GuideLostWaitSeconds { get => guideLostWaitSeconds; set => Set(ref guideLostWaitSeconds, Math.Max(10, value)); }
        /// <summary>What happens when the star is not found again within the wait.</summary>
        [JsonProperty] public GuideLostAction GuideLostAction { get => guideLostAction; set => Set(ref guideLostAction, value); }
        /// <summary>Start light frames only while the guiding error is below the limit, and restart a frame when it stays above it.</summary>
        [JsonProperty] public bool GuidingCheck { get => guidingCheck; set => Set(ref guidingCheck, value); }
        /// <summary>The guiding error limit in guide camera pixels.</summary>
        [JsonProperty] public double GuidingLimitPixels { get => guidingLimitPixels; set => Set(ref guidingLimitPixels, Math.Max(0.1, value)); }
        /// <summary>How long to wait before a frame for the guiding error to come down; then the frame starts anyway.</summary>
        [JsonProperty] public int GuidingCheckWaitSeconds { get => guidingCheckWaitSeconds; set => Set(ref guidingCheckWaitSeconds, Math.Max(10, value)); }
        /// <summary>While NINA's sequence runs, disconnecting the guider also makes PHD2 disconnect its equipment and close.</summary>
        [JsonProperty] public bool CloseGuiderAppOnDisconnect { get => closeGuiderAppOnDisconnect; set => Set(ref closeGuiderAppOnDisconnect, value); }
        /// <summary>While NINA's sequence runs, disconnecting the mount also closes its ASCOM program (e.g. GS Server); PHD2 lets go of it first.</summary>
        [JsonProperty] public bool CloseMountAppOnDisconnect { get => closeMountAppOnDisconnect; set => Set(ref closeMountAppOnDisconnect, value); }
        /// <summary>With safety: what happens when it turns unsafe during the night, once 1 Begin has finished.</summary>
        [JsonProperty] public UnsafeAction UnsafeAction { get => unsafeAction; set => Set(ref unsafeAction, value); }
        /// <summary>Closed up for the weather: 4 End runs when it is still unsafe after this many hours, or when the night ends, whichever comes first.</summary>
        [JsonProperty] public double CloseUpMaxHours { get => closeUpMaxHours; set => Set(ref closeUpMaxHours, Math.Max(0.25, value)); }
        /// <summary>Text size of the Observatory Planner panel (10 to 18; NINA's own text is 12). The whole panel scales with it.</summary>
        [JsonProperty] public double PanelTextSize { get => panelTextSize; set => Set(ref panelTextSize, Math.Round(Math.Max(10, Math.Min(18, value)) * 2) / 2); }
        /// <summary>Name of the workflow last loaded or saved from the Sequence tab.</summary>
        [JsonProperty] public string WorkflowName { get => workflowName; set => Set(ref workflowName, value); }
        /// <summary>Takes every setting from <paramref name="o"/> (switching NINA profile keeps this same object).</summary>
        public void CopyFrom(PlannerOptions o) {
            RunMode = o.RunMode; GapMinutes = o.GapMinutes; GapMount = o.GapMount; GapCloseDome = o.GapCloseDome;
            DefaultDelayFirst = o.DefaultDelayFirst; DefaultDelayBetween = o.DefaultDelayBetween; DefaultOrder = o.DefaultOrder;
            ConfirmDeleteTarget = o.ConfirmDeleteTarget; ConfirmDeleteExposure = o.ConfirmDeleteExposure; NightLimitEnabled = o.NightLimitEnabled; NightLimit = o.NightLimit; CloseUpEnd = o.CloseUpEnd;
            MountRecovery = o.MountRecovery; MountRecoveryTries = o.MountRecoveryTries; CloseRoofWhenRecoveryFails = o.CloseRoofWhenRecoveryFails;
            DeviceRecovery = o.DeviceRecovery; DeviceRecoveryMinutes = o.DeviceRecoveryMinutes; DeviceMissingWarnMinutes = o.DeviceMissingWarnMinutes;
            SafeDelaySeconds = o.SafeDelaySeconds; AutoStartOnLaunch = o.AutoStartOnLaunch; AutofocusAfterBegin = o.AutofocusAfterBegin;
            Stage2Handler = o.Stage2Handler;
            GuideLostWatch = o.GuideLostWatch; GuideLostWaitSeconds = o.GuideLostWaitSeconds; GuideLostAction = o.GuideLostAction;
            GuidingCheck = o.GuidingCheck; GuidingLimitPixels = o.GuidingLimitPixels; GuidingCheckWaitSeconds = o.GuidingCheckWaitSeconds;
            CloseGuiderAppOnDisconnect = o.CloseGuiderAppOnDisconnect; CloseMountAppOnDisconnect = o.CloseMountAppOnDisconnect;
            UnsafeAction = o.UnsafeAction; CloseUpMaxHours = o.CloseUpMaxHours; WorkflowName = o.WorkflowName; PanelTextSize = o.PanelTextSize;
            KeepConnected.Clear();
            foreach (var d in o.KeepConnected) { KeepConnected.Add(d); }
        }

        /// <summary>The run loops every night and watches "safe": the safety monitor (WithSafety) or the dome shutter (WithDome).</summary>
        public bool UsesSafety => RunMode != RunMode.WithoutSafety;

        /// <summary>The planner opens, closes and parks the dome itself. False when the observatory runs the dome (WithDome).</summary>
        public bool PlannerHandlesDome => RunMode != RunMode.WithDome;

        /// <summary>Starting by itself when NINA starts only makes sense for a run that loops and watches the weather, not for Manual.</summary>
        public bool CanAutoStart => RunMode != RunMode.WithoutSafety;

        /// <summary>The device the run depends on for "safe" is always kept connected: the safety monitor with safety, the dome with the dome shutter.</summary>
        public bool Keeps(string device) => KeepConnected.Contains(device)
            || (RunMode == RunMode.WithSafety && device == "Safety Monitor")
            || (RunMode == RunMode.WithDome && device == "Dome");

        /// <summary>Who tells the planner it is safe, for messages ("the safety monitor", "the dome shutter").</summary>
        public string SafetySourceName => RunMode == RunMode.WithDome ? "the dome shutter" : "the safety monitor";
    }
}
