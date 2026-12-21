using MatjesImager.Hardware;
using MatjesUtils;
using System;
using System.Collections.Generic;
using System.Text;

namespace MatjesImager.ViewModels
{
    /// <summary>
    /// The fixed piezo and sheet positions used in preview, shared by all steps that run in preview.
    /// The idle scan picks up changes to the scan head properties directly
    /// </summary>
    public class PositionsViewModel : ViewModelBase
    {
        private double _zStepVolts = 0.005;

        private VolumeScanViewModel? _stack;

        public PositionsViewModel()
        {
            Scanhead.PropertyChanged += Scanhead_PropertyChanged;
        }

        private void Scanhead_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ScanControl.MaxSheetExtentVolts) || e.PropertyName == nameof(ScanControl.RunningFrameRateHz)
                || e.PropertyName == nameof(ScanControl.RunningMaxSheetExtentVolts))
            {
                RaisePropertyChanged(nameof(SheetLimitText));
                RaisePropertyChanged(nameof(IsSheetAtRunningLimit));
            }
        }

        /// <summary>
        /// How the sheet extents limit the frame rate, and while a scan runs, how wide the sheets may be at its frame rate
        /// </summary>
        public string SheetLimitText
        {
            get
            {
                double extent = Scanhead.MaxSheetExtentVolts;
                int maxHz = Microscope.SheetLimits.MaxFrameRateHz(extent);
                string text = maxHz > 0
                    ? $"Widest sheet {extent:F2} V: scans up to {maxHz} Hz."
                    : $"Widest sheet {extent:F2} V is too wide for any scan.";
                int runningHz = Scanhead.RunningFrameRateHz;
                if (runningHz > 0)
                    text += $" At the running {runningHz} Hz each sheet may span at most {Scanhead.RunningMaxSheetExtentVolts:F2} V; lower the frame rate for wider sheets.";
                string problem = Microscope.SheetLimitsProblem;
                return problem == "" ? text : $"{text} {problem}";
            }
        }

        /// <summary>
        /// Indicates whether a sheet is as wide as the running frame rate allows, so that it cannot be widened further
        /// </summary>
        public bool IsSheetAtRunningLimit => Scanhead.MaxSheetExtentVolts >= Scanhead.RunningMaxSheetExtentVolts - 1e-6;

        /// <summary>
        /// The maximum command voltage of the z-mirrors
        /// </summary>
        public static double Z_V_Max => Properties.Settings.Default.MirrorMaxVolts;

        /// <summary>
        /// The minimum command voltage of the z-mirrors
        /// </summary>
        public static double Z_V_Min => Properties.Settings.Default.MirrorMinVolts;

        /// <summary>
        /// Control of mirrors and piezo
        /// </summary>
        public ScanControl Scanhead => App.LightSheet.ScanHead;

        /// <summary>
        /// The voltage step of the fine z-adjustment buttons
        /// </summary>
        public double ZStepVolts
        {
            get { return _zStepVolts; }
            set { _zStepVolts = Math.Abs(value); RaisePropertyChanged(nameof(ZStepVolts)); }
        }

        /// <summary>
        /// The volume scan step whose stack start and end are marked from the current piezo position, null if there is none (design time)
        /// </summary>
        public VolumeScanViewModel? Stack
        {
            get { return _stack; }
            set { _stack = value; RaisePropertyChanged(nameof(Stack)); RaisePropertyChanged(nameof(CanMarkStack)); }
        }

        /// <summary>
        /// Indicates whether the stack start and end can be marked
        /// </summary>
        public bool CanMarkStack => _stack != null;

        /// <summary>
        /// Sets the top (start) of the volume scan stack to the current piezo position
        /// </summary>
        public void MarkStackTop()
        {
            if (_stack != null)
                _stack.StartMicrons = Scanhead.Piezo_Fixed_Microns;
        }

        /// <summary>
        /// Sets the bottom (end) of the volume scan stack to the current piezo position
        /// </summary>
        public void MarkStackBottom()
        {
            if (_stack != null)
                _stack.EndMicrons = Scanhead.Piezo_Fixed_Microns;
        }

        /// <summary>
        /// Sign of a sheet z-voltage change that moves the sheet ventrally. The y-mirrors deflect the sheet down for positive voltages,
        /// but the excitation objective inverts that, so a more negative voltage moves the sheet ventrally. The piezo is the other way
        /// round: larger positions move the focal plane ventrally. The z sliders are reversed so that right is ventral for all three
        /// </summary>
        public const int VentralVoltsSign = -1;

        /// <summary>
        /// Moves the z-position of sheet 1 by a number of fine steps, ventrally for positive steps and dorsally for negative steps
        /// </summary>
        public void NudgeZ1Ventral(int steps)
        {
            Scanhead.Z1_Fixed = Math.Clamp(Scanhead.Z1_Fixed + VentralVoltsSign * steps * ZStepVolts, Z_V_Min, Z_V_Max);
        }

        /// <summary>
        /// Moves the z-position of sheet 2 by a number of fine steps, ventrally for positive steps and dorsally for negative steps
        /// </summary>
        public void NudgeZ2Ventral(int steps)
        {
            Scanhead.Z2_Fixed = Math.Clamp(Scanhead.Z2_Fixed + VentralVoltsSign * steps * ZStepVolts, Z_V_Min, Z_V_Max);
        }
    }
}
