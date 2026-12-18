using MatjesImager.Hardware;
using MatjesUtils;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Threading;

namespace MatjesImager.ViewModels
{
    /// <summary>
    /// A rectangle drawn over the shared live image. Coordinates are frame pixels; Axes positions items by their center
    /// </summary>
    public class OverlayRectangle : PropertyChangeNotification
    {
        private double _centerX, _centerY, _width, _height;

        public double CenterX { get { return _centerX; } private set { _centerX = value; RaisePropertyChanged(nameof(CenterX)); } }

        public double CenterY { get { return _centerY; } private set { _centerY = value; RaisePropertyChanged(nameof(CenterY)); } }

        public double Width { get { return _width; } private set { _width = value; RaisePropertyChanged(nameof(Width)); } }

        public double Height { get { return _height; } private set { _height = value; RaisePropertyChanged(nameof(Height)); } }

        /// <summary>
        /// Places the rectangle by its top left corner and size
        /// </summary>
        public void Set(double left, double top, double width, double height)
        {
            Width = width;
            Height = height;
            CenterX = left + width / 2;
            CenterY = top + height / 2;
        }
    }

    /// <summary>
    /// The highest frame rate for a number of camera rows, for the table in the ROI step
    /// </summary>
    public record RowRate(int Rows, double CameraMaxFrameRateHz, int MaxFrameRateHz);

    /// <summary>
    /// Workflow step 2: selects the camera region of interest (DCAM subarray). The step shows the full sensor, the user drags a rectangle
    /// on the live image or types the ROI, and accepting stores it for all following scans (and in the user settings).
    /// The Fusion reads out row by row, so fewer rows allow faster frame rates: the step shows the highest frame rate calculated from
    /// the camera's readout timing, the figure the camera itself reports, and can measure the frame rate the camera actually delivers
    /// </summary>
    public class RoiViewModel : StepViewModel
    {
        #region Constants

        /// <summary>
        /// The smallest ROI width and height that can be selected
        /// </summary>
        public const int MinRoiSize = 64;

        /// <summary>
        /// How long the camera runs at the highest frame rate to measure it
        /// </summary>
        private static readonly TimeSpan _measureDuration = TimeSpan.FromSeconds(3);

        /// <summary>
        /// Row counts listed in the frame rate table
        /// </summary>
        private static readonly int[] _tableRows = [2304, 2048, 1536, 1024, 768, 512, 256, 128];

        #endregion

        #region Members

        private Microscope lightSheet => App.LightSheet;

        private readonly PreviewViewModel _preview;

        private CameraRoi _editedRoi;

        private bool _isShowingFullSensor;

        private (double X, double Y)? _dragStart;

        private string _statusMessage = "";

        private string _measurementResult = "";

        private bool _isMeasuring;

        private readonly DispatcherTimer _measureTimer;

        private int _measuredRateHz;

        private readonly OverlayRectangle _roiRectangle = new OverlayRectangle();

        #endregion

        public RoiViewModel(PreviewViewModel preview) : base(2, "Camera ROI", MicroscopeMode.Preview)
        {
            _preview = preview;
            _editedRoi = lightSheet.Roi;
            Overlay = new ObservableCollection<OverlayRectangle> { _roiRectangle };
            _measureTimer = new DispatcherTimer { Interval = _measureDuration };
            _measureTimer.Tick += MeasureTimer_Tick;
            RowRates = _tableRows.Select(rows => new RowRate(rows, FusionTiming.MaxFrameRateHz(rows),
                Microscope.MaxFrameRateFor(new CameraRoi(0, 0, FusionTiming.SensorWidth, rows)))).ToList();
            UpdateState();
            lightSheet.PropertyChanged += LightSheet_PropertyChanged;
            StatusMessage = "Drag a rectangle on the full-sensor image or type the ROI, then press Accept. Fewer rows allow faster frame rates.";
        }

        /// <summary>
        /// Follows the sheet extents in the position controls, which limit the frame rate
        /// </summary>
        private void LightSheet_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(Microscope.SheetMaxFrameRateHz))
                return;
            RaisePropertyChanged(nameof(MaxFrameRateHz));
            RaisePropertyChanged(nameof(SheetMaxFrameRateHz));
            RaisePropertyChanged(nameof(IsLimitedBySheets));
            RaisePropertyChanged(nameof(SheetExtentVolts));
            UpdateState();
        }

        /// <summary>
        /// Raised when a new ROI was accepted
        /// </summary>
        public event EventHandler? RoiAccepted;

        #region Properties

        /// <summary>
        /// The ROI being edited, in sensor pixels
        /// </summary>
        public CameraRoi EditedRoi
        {
            get { return _editedRoi; }
            private set
            {
                _editedRoi = CameraRoi.Snapped(value, MinRoiSize);
                RaisePropertyChanged(nameof(EditedRoi));
                RaisePropertyChanged(nameof(RoiX));
                RaisePropertyChanged(nameof(RoiY));
                RaisePropertyChanged(nameof(RoiWidth));
                RaisePropertyChanged(nameof(RoiHeight));
                RaisePropertyChanged(nameof(IsEdited));
                RaisePropertyChanged(nameof(CalculatedMaxFrameRateHz));
                RaisePropertyChanged(nameof(CalculatedMinFrameIntervalMs));
                RaisePropertyChanged(nameof(MaxFrameRateHz));
                RaisePropertyChanged(nameof(IsLimitedByScanHardware));
                RaisePropertyChanged(nameof(IsLimitedBySheets));
                UpdateOverlay();
                UpdateState();
            }
        }

        /// <summary>
        /// First sensor column of the edited ROI
        /// </summary>
        public int RoiX { get { return EditedRoi.X; } set { EditedRoi = EditedRoi with { X = value }; } }

        /// <summary>
        /// First sensor row of the edited ROI
        /// </summary>
        public int RoiY { get { return EditedRoi.Y; } set { EditedRoi = EditedRoi with { Y = value }; } }

        /// <summary>
        /// Columns of the edited ROI
        /// </summary>
        public int RoiWidth { get { return EditedRoi.Width; } set { EditedRoi = EditedRoi with { Width = value }; } }

        /// <summary>
        /// Rows of the edited ROI, which set the highest frame rate
        /// </summary>
        public int RoiHeight { get { return EditedRoi.Height; } set { EditedRoi = EditedRoi with { Height = value }; } }

        /// <summary>
        /// The ROI all scans use
        /// </summary>
        public CameraRoi AcceptedRoi => lightSheet.Roi;

        /// <summary>
        /// Indicates whether the edited ROI differs from the accepted one
        /// </summary>
        public bool IsEdited => EditedRoi != AcceptedRoi;

        /// <summary>
        /// The highest camera frame rate for the edited ROI, calculated from the Fusion's readout timing in synchronous readout mode
        /// </summary>
        public double CalculatedMaxFrameRateHz => Microscope.CameraMaxFrameRateHz(EditedRoi);

        /// <summary>
        /// The shortest frame interval (and exposure) for the edited ROI in ms
        /// </summary>
        public double CalculatedMinFrameIntervalMs => 1000.0 / CalculatedMaxFrameRateHz;

        /// <summary>
        /// The highest whole-number frame rate scans may use with the edited ROI (camera, scan hardware and sheet extent limit)
        /// </summary>
        public int MaxFrameRateHz => lightSheet.MaxFrameRateWithSheetsFor(EditedRoi);

        /// <summary>
        /// The highest frame rate the current sheet extents allow
        /// </summary>
        public int SheetMaxFrameRateHz => lightSheet.SheetMaxFrameRateHz;

        /// <summary>
        /// The total sweep of the widest sheet in volts
        /// </summary>
        public double SheetExtentVolts => lightSheet.ScanHead.MaxSheetExtentVolts;

        /// <summary>
        /// Indicates whether the sheet extents rather than the camera or scan hardware limit the frame rate of the edited ROI
        /// </summary>
        public bool IsLimitedBySheets => SheetMaxFrameRateHz < Microscope.MaxFrameRateFor(EditedRoi);

        /// <summary>
        /// The frame rate limit of the scan hardware from the user settings
        /// </summary>
        public static int ScanHardwareMaxFrameRateHz => Microscope.ScanHardwareMaxFrameRateHz;

        /// <summary>
        /// Indicates whether the scan hardware rather than the camera limits the frame rate of the edited ROI
        /// </summary>
        public bool IsLimitedByScanHardware => CalculatedMaxFrameRateHz >= ScanHardwareMaxFrameRateHz + 1;

        /// <summary>
        /// The highest frame rate for a range of row counts
        /// </summary>
        public IReadOnlyList<RowRate> RowRates { get; }

        /// <summary>
        /// The readout timing the camera reported the last time it was armed, for comparison with the calculation
        /// </summary>
        public string CameraReportedTiming
        {
            get
            {
                var timing = lightSheet.LastCameraTiming;
                if (timing == null)
                    return "The camera has not reported its timing yet.";
                string Ms(double? seconds) => seconds.HasValue ? $"{seconds.Value * 1000:F3} ms" : "not reported";
                string rate = timing.MinTriggerIntervalSeconds is double interval && interval > 0 ? $" ({1 / interval:F1} Hz)" : "";
                string line = timing.LineIntervalSeconds is double l ? $"{l * 1e6:F3} us" : "not reported";
                return $"Camera reports for {timing.Roi.Width} x {timing.Roi.Height}: readout {Ms(timing.ReadoutTimeSeconds)}, " +
                    $"minimum trigger interval {Ms(timing.MinTriggerIntervalSeconds)}{rate}, line interval {line}. " +
                    $"Calculated: {FusionTiming.MinTriggerIntervalSeconds(timing.Roi.Height) * 1000:F3} ms ({FusionTiming.MaxFrameRateHz(timing.Roi.Height):F1} Hz).";
            }
        }

        /// <summary>
        /// Indicates whether the live image shows the whole sensor
        /// </summary>
        public bool IsShowingFullSensor
        {
            get { return _isShowingFullSensor; }
            private set { _isShowingFullSensor = value; RaisePropertyChanged(nameof(IsShowingFullSensor)); }
        }

        /// <summary>
        /// Indicates whether a frame rate measurement is running
        /// </summary>
        public bool IsMeasuring
        {
            get { return _isMeasuring; }
            private set { _isMeasuring = value; RaisePropertyChanged(nameof(IsMeasuring)); }
        }

        /// <summary>
        /// The result of the last frame rate measurement
        /// </summary>
        public string MeasurementResult
        {
            get { return _measurementResult; }
            private set { _measurementResult = value; RaisePropertyChanged(nameof(MeasurementResult)); }
        }

        /// <summary>
        /// Instructions and errors shown in the panel
        /// </summary>
        public string StatusMessage
        {
            get { return _statusMessage; }
            private set { _statusMessage = value; RaisePropertyChanged(nameof(StatusMessage)); }
        }

        /// <summary>
        /// The edited ROI drawn over the live image
        /// </summary>
        public ObservableCollection<OverlayRectangle> Overlay { get; }

        public override System.Collections.IEnumerable? ImageOverlay => Overlay;

        #endregion

        #region Methods

        /// <summary>
        /// Shows the whole sensor so that an ROI can be drawn on it
        /// </summary>
        public void ShowFullSensor()
        {
            if (IsInDesignMode || !IsActive)
                return;
            StopMeasurement();
            try
            {
                int rate = _preview.StartPreview(CameraRoi.FullSensor);
                IsShowingFullSensor = true;
                StatusMessage = $"Showing the full sensor at {rate} Hz. Drag a rectangle on the image or type the ROI.";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not show the full sensor: {ex.Message}";
            }
            UpdateOverlay();
            RaisePropertyChanged(nameof(CameraReportedTiming));
        }

        /// <summary>
        /// Shows only the accepted ROI, as all other steps do
        /// </summary>
        public void ShowAcceptedRoi()
        {
            if (IsInDesignMode || !IsActive)
                return;
            StopMeasurement();
            try
            {
                int rate = _preview.StartPreview();
                IsShowingFullSensor = false;
                StatusMessage = $"Showing the accepted ROI ({AcceptedRoi}) at {rate} Hz.";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not start the preview: {ex.Message}";
            }
            UpdateOverlay();
            RaisePropertyChanged(nameof(CameraReportedTiming));
        }

        /// <summary>
        /// Stores the edited ROI for all following scans and shows it
        /// </summary>
        public void Accept()
        {
            lightSheet.SetCameraRoi(EditedRoi);
            EditedRoi = lightSheet.Roi;
            RaisePropertyChanged(nameof(AcceptedRoi));
            RaisePropertyChanged(nameof(IsEdited));
            UpdateState();
            RoiAccepted?.Invoke(this, EventArgs.Empty);
            ShowAcceptedRoi();
            StatusMessage = $"Accepted {AcceptedRoi}. Scans can now run at up to {lightSheet.MaxFrameRateHz} frames per second.";
        }

        /// <summary>
        /// Goes back to the accepted ROI
        /// </summary>
        public void Revert()
        {
            EditedRoi = AcceptedRoi;
        }

        /// <summary>
        /// Centers the edited ROI on the sensor
        /// </summary>
        public void Center(bool horizontally, bool vertically)
        {
            EditedRoi = EditedRoi.Centered(horizontally, vertically);
        }

        /// <summary>
        /// Sets the number of rows of the edited ROI, keeping its vertical center
        /// </summary>
        public void SetRows(int rows)
        {
            int center = EditedRoi.Y + EditedRoi.Height / 2;
            EditedRoi = EditedRoi with { Y = center - rows / 2, Height = rows };
        }

        /// <summary>
        /// Runs the accepted ROI at its highest frame rate for a few seconds and reports the frame rate the camera delivered
        /// and the triggers it missed. Afterwards the preview returns to its own frame rate
        /// </summary>
        public void MeasureMaxFrameRate()
        {
            if (IsInDesignMode || !IsActive || IsMeasuring)
                return;
            if (IsEdited)
            {
                MeasurementResult = "Accept the ROI first: the measurement uses the accepted ROI.";
                return;
            }
            try
            {
                _measuredRateHz = _preview.StartPreview(frameRateHz: lightSheet.MaxFrameRateHz);
            }
            catch (Exception ex)
            {
                MeasurementResult = $"Could not start the measurement: {ex.Message}";
                return;
            }
            IsShowingFullSensor = false;
            UpdateOverlay();
            RaisePropertyChanged(nameof(CameraReportedTiming));
            IsMeasuring = true;
            MeasurementResult = $"Measuring at {_measuredRateHz} Hz...";
            _measureTimer.Start();
        }

        private void MeasureTimer_Tick(object? sender, EventArgs e)
        {
            _measureTimer.Stop();
            if (!IsMeasuring)
                return;
            IsMeasuring = false;
            var camera = lightSheet.Camera;
            if (camera == null || camera.FrameIndex < 2)
            {
                MeasurementResult = $"No frames arrived at {_measuredRateHz} Hz.";
            }
            else
            {
                string verdict = camera.MissedFrames == 0 ? "The camera kept up." : "The camera missed triggers: this rate is too fast for the ROI.";
                MeasurementResult = $"Triggered at {_measuredRateHz} Hz for {_measureDuration.TotalSeconds:F0} s: the camera delivered {camera.FrameRate:F2} frames per second " +
                    $"({camera.FrameIndex} frames), {camera.MissedFrames} missed. {verdict}";
            }
            ShowAcceptedRoi();
        }

        /// <summary>
        /// Stops a measurement without a result. The caller restarts the preview
        /// </summary>
        private void StopMeasurement()
        {
            _measureTimer.Stop();
            if (IsMeasuring)
                MeasurementResult = "The measurement was interrupted.";
            IsMeasuring = false;
        }

        /// <summary>
        /// Places the rectangle of the edited ROI in frame pixels of the running camera ROI
        /// </summary>
        private void UpdateOverlay()
        {
            var running = IsInDesignMode ? null : lightSheet.RunningRoi;
            double offsetX = running?.X ?? 0;
            double offsetY = running?.Y ?? 0;
            _roiRectangle.Set(EditedRoi.X - offsetX, EditedRoi.Y - offsetY, EditedRoi.Width, EditedRoi.Height);
        }

        /// <summary>
        /// Converts a frame pixel of the live image to a sensor pixel
        /// </summary>
        private (double X, double Y) ToSensor(double x, double y)
        {
            var running = lightSheet.RunningRoi;
            return (x + (running?.X ?? 0), y + (running?.Y ?? 0));
        }

        internal override void ImageMouseDown(double x, double y)
        {
            if (IsMeasuring || lightSheet.RunningRoi == null)
                return;
            _dragStart = ToSensor(x, y);
        }

        internal override void ImageMouseMove(double x, double y)
        {
            if (_dragStart is not { } start)
                return;
            var (sensorX, sensorY) = ToSensor(x, y);
            EditedRoi = CameraRoi.FromCorners(start.X, start.Y, sensorX, sensorY, MinRoiSize);
        }

        internal override void ImageMouseUp(double x, double y)
        {
            if (_dragStart == null)
                return;
            ImageMouseMove(x, y);
            _dragStart = null;
        }

        private void UpdateState()
        {
            if (IsEdited)
            {
                State = StepState.NeedsAttention;
                StateHint = $"The edited ROI is not accepted yet. Scans use {AcceptedRoi}";
            }
            else
            {
                State = StepState.Done;
                StateHint = $"{AcceptedRoi}, up to {Microscope.MaxFrameRateFor(AcceptedRoi)} frames per second with narrow enough sheets";
            }
        }

        protected override void OnActivated()
        {
            RaisePropertyChanged(nameof(AcceptedRoi));
            RaisePropertyChanged(nameof(IsEdited));
            ShowFullSensor();
        }

        /// <summary>
        /// The shell restores the accepted ROI when the next step runs in preview (or stops the microscope)
        /// </summary>
        protected override void OnDeactivated()
        {
            StopMeasurement();
            _dragStart = null;
            IsShowingFullSensor = false;
        }

        #endregion

        #region IDisposable

        override protected void Dispose(bool disposing)
        {
            if (!IsDisposed && disposing)
            {
                Deactivate();
                _measureTimer.Stop();
                _measureTimer.Tick -= MeasureTimer_Tick;
            }
            base.Dispose(disposing);
        }

        #endregion
    }
}
