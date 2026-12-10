using System;
using System.Collections.Generic;

namespace NINA.ObservatoryPlanner.Core {

    /// <summary>The sentence the panel shows while an instruction runs: "Slewing to M 33", "Cooling the camera". Unknown instructions show their own name.</summary>
    public static class StepWording {
        private static readonly Dictionary<string, string> Words = new(StringComparer.Ordinal) {
            ["SlewScopeToRaDec"] = "Slewing to {0}",
            ["Center"] = "Centering {0} (plate solving)",
            ["CenterAndRotate"] = "Centering and rotating {0} (plate solving)",
            ["PlannerRotate"] = "Rotating the camera",
            ["StartGuiding"] = "Starting guiding",
            ["StopGuiding"] = "Stopping guiding",
            ["RunAutofocus"] = "Autofocusing",
            ["AutofocusAfterFilterChange"] = "Autofocusing after the filter change",
            ["PlannerAutofocusOnFilterChange"] = "Autofocusing after the filter change",
            ["SwitchFilter"] = "Changing the filter",
            ["CoolCamera"] = "Cooling the camera",
            ["WarmCamera"] = "Warming the camera",
            ["ParkScope"] = "Parking the mount",
            ["UnparkScope"] = "Unparking the mount",
            ["FindHome"] = "Finding the mount's home position",
            ["SetTracking"] = "Setting the mount tracking",
            ["OpenDomeShutter"] = "Opening the dome",
            ["CloseDomeShutter"] = "Closing the dome",
            ["EnableDomeSynchronization"] = "Switching dome following on",
            ["DisableDomeSynchronization"] = "Switching dome following off",
            ["ConnectEquipment"] = "Connecting equipment",
            ["ConnectAllEquipment"] = "Connecting all equipment",
            ["DisconnectAllEquipment"] = "Disconnecting all equipment",
            ["WaitForTime"] = "Waiting for a set time",
            ["WaitForTimeSpan"] = "Waiting",
            ["SetSwitchValue"] = "Setting a switch",
            ["DitherAfterExposures"] = "Dithering",
            ["MeridianFlipTrigger"] = "Meridian flip",
            ["PlannerOpenPanel"] = "Opening the flat panel cover",
        };

        /// <summary>The sentence for an instruction; <paramref name="target"/> fills in "to {0}" where the instruction moves to or centers a target.</summary>
        public static string Describe(string typeName, string itemName, string target = null) {
            if (typeName != null && Words.TryGetValue(typeName, out var text)) {
                return string.Format(text, string.IsNullOrWhiteSpace(target) ? "the target" : target);
            }
            return string.IsNullOrWhiteSpace(itemName) ? "Running an instruction" : itemName.Trim();
        }

        /// <summary>The imaging line: the target, the filter, the length and which exposure of the row this is.</summary>
        public static string Imaging(string target, string filterLabel, double seconds, int number, int count) =>
            $"{target}: {filterLabel}{seconds:0.#} s, exposure {number} of {count}";
    }
}
