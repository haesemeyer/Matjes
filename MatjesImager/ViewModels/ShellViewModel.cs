using MatjesImager.Hardware;
using MatjesUtils;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;

namespace MatjesImager.ViewModels
{
    /// <summary>
    /// View model of the main window: the ordered workflow steps, the selected step and the shared microscope.
    /// Selecting a step switches the microscope into the mode the step requires
    /// </summary>
    public class ShellViewModel : ViewModelBase
    {
        private StepViewModel? _selectedStep;

        private string _statusMessage = "";

        public ShellViewModel()
        {
            Positions = new PositionsViewModel();
            Preview = new PreviewViewModel();
            Roi = new RoiViewModel(Preview);
            ZCalibration = new ZCalibrationViewModel();
            VolumeScan = new VolumeScanViewModel(ZCalibration);
            Experiment = new ExperimentViewModel(VolumeScan);
            Positions.Stack = VolumeScan;
            Roi.RoiAccepted += Roi_RoiAccepted;
            Experiment.PropertyChanged += Step_PropertyChanged;
            Steps = new ObservableCollection<StepViewModel>
            {
                Preview,
                Roi,
                ZCalibration,
                VolumeScan,
                Experiment,
            };
            if (IsInDesignMode)
            {
                _selectedStep = ZCalibration;
                return;
            }
            SelectedStep = Steps[0];
        }

        #region Properties

        /// <summary>
        /// The shared microscope
        /// </summary>
        public Microscope LightSheet => App.LightSheet;

        /// <summary>
        /// The shared position controls shown for steps that run in preview
        /// </summary>
        public PositionsViewModel Positions { get; }

        /// <summary>
        /// The preview step, which also holds the preview settings shared by all steps running in preview
        /// </summary>
        public PreviewViewModel Preview { get; }

        /// <summary>
        /// The camera ROI step
        /// </summary>
        public RoiViewModel Roi { get; }

        /// <summary>
        /// The z-calibration step
        /// </summary>
        public ZCalibrationViewModel ZCalibration { get; }

        /// <summary>
        /// The volume scan setup step
        /// </summary>
        public VolumeScanViewModel VolumeScan { get; }

        /// <summary>
        /// The experiment step
        /// </summary>
        public ExperimentViewModel Experiment { get; }

        /// <summary>
        /// False while the selected step does not let the user switch steps, e.g. during an experiment
        /// </summary>
        public bool CanChangeStep => _selectedStep?.LocksNavigation != true;

        /// <summary>
        /// The workflow steps in order
        /// </summary>
        public ObservableCollection<StepViewModel> Steps { get; }

        /// <summary>
        /// The step whose panel is shown. Setting it switches the microscope into the mode the step requires
        /// </summary>
        public StepViewModel? SelectedStep
        {
            get { return _selectedStep; }
            set
            {
                if (value == _selectedStep)
                    return;
                if (!CanChangeStep)
                {
                    // Puts the step list back on the step that holds the navigation lock
                    RaisePropertyChanged(nameof(SelectedStep));
                    return;
                }
                _selectedStep?.Deactivate();
                _selectedStep = value;
                RaisePropertyChanged(nameof(SelectedStep));
                RaisePropertyChanged(nameof(CanChangeStep));
                if (value == null)
                    return;
                if (EnterMode(value.RequiredMode))
                    value.Activate();
            }
        }

        /// <summary>
        /// Hardware errors and other messages that concern the whole application
        /// </summary>
        public string StatusMessage
        {
            get { return _statusMessage; }
            private set { _statusMessage = value; RaisePropertyChanged(nameof(StatusMessage)); }
        }

        #endregion

        #region Methods

        /// <summary>
        /// Stops and restarts the microscope if it is not already in the requested mode.
        /// Steps 1 to 3 all run in preview so moving between them does not touch the hardware.
        /// Volume scans need parameters only the step itself has, so for those the microscope is stopped and the step starts its own scan
        /// </summary>
        /// <param name="mode">The requested mode or null to leave the microscope as it is</param>
        /// <returns>True if the microscope is in the requested mode</returns>
        private bool EnterMode(MicroscopeMode? mode)
        {
            if (IsInDesignMode || mode == null)
                return true;
            // Preview steps share the running preview, unless it shows another camera ROI (the ROI step shows the full sensor)
            if (mode == MicroscopeMode.Off && LightSheet.Mode == MicroscopeMode.Off)
                return true;
            if (mode == MicroscopeMode.Preview && LightSheet.Mode == MicroscopeMode.Preview && LightSheet.RunningRoi == LightSheet.Roi)
                return true;
            try
            {
                switch (mode)
                {
                    case MicroscopeMode.Preview:
                        Preview.StartPreview();
                        break;
                    case MicroscopeMode.Off:
                    case MicroscopeMode.VolumeScan:
                        LightSheet.Stop();
                        break;
                    default:
                        LightSheet.Stop();
                        throw new NotSupportedException($"The shell cannot enter {mode} mode.");
                }
                StatusMessage = "";
                return true;
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not start {mode}: {ex.Message}";
                return false;
            }
        }

        private void Step_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(StepViewModel.LocksNavigation))
                RaisePropertyChanged(nameof(CanChangeStep));
        }

        private void Roi_RoiAccepted(object? sender, EventArgs e)
        {
            VolumeScan.CameraRoiChanged();
        }

        #endregion

        #region IDisposable

        override protected void Dispose(bool disposing)
        {
            if (!IsDisposed && disposing)
            {
                _selectedStep?.Deactivate();
                Roi.RoiAccepted -= Roi_RoiAccepted;
                Experiment.PropertyChanged -= Step_PropertyChanged;
                foreach (var step in Steps)
                    step.Dispose();
                Positions.Dispose();
                if (!IsInDesignMode)
                    LightSheet.Stop();
            }
            base.Dispose(disposing);
        }

        #endregion
    }
}
