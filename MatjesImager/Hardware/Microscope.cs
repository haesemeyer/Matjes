using MatjesImager.Properties;
using MatjesUtils;
using System;
using System.Collections.Generic;
using System.Text;

namespace MatjesImager.Hardware
{
    /// <summary>
    /// What the microscope is currently doing. Recording is a volume scan whose frames are saved
    /// </summary>
    public enum MicroscopeMode { Off = 0, Preview = 1, VolumeScan = 2, Recording = 3 }

    /// <summary>
    /// Thrown when a scan is started faster than the camera ROI and scan hardware allow
    /// </summary>
    public class FrameRateTooHighException : ArgumentOutOfRangeException
    {
        public FrameRateTooHighException(int requestedHz, int maxHz)
            : base("frameRateHz", $"{requestedHz} Hz is above the highest frame rate of {maxHz} Hz for the camera ROI, scan hardware and sheet extents.")
        {
            MaxFrameRateHz = maxHz;
        }

        /// <summary>
        /// The highest allowed frame rate
        /// </summary>
        public int MaxFrameRateHz { get; }
    }

    /// <summary>
    /// Thrown when a scan is started with sheets that are wider than the galvos may sweep at its frame rate
    /// </summary>
    public class SheetTooWideException : ArgumentOutOfRangeException
    {
        public SheetTooWideException(int frameRateHz, double extentVolts, double maxExtentVolts)
            : base("frameRateHz", maxExtentVolts > 0
                ? $"At {frameRateHz} Hz the sheets may be at most {maxExtentVolts:F2} V wide, the widest sheet is {extentVolts:F2} V. Narrow the sheets or lower the frame rate."
                : $"The sheet scan limits (SheetExtentLimits) allow no scan at {frameRateHz} Hz.")
        {
        }
    }

    public unsafe class Microscope : PropertyChangeNotification, IDisposable
    {
        private MicroscopeMode _mode = MicroscopeMode.Off;

        private CameraStream? _camera;

        private AIStream? _hardwareRead;

        private IAnalogProcessor<Tuple<long, double>>? _analogProcessor;

        private CameraRoi _roi;

        private CameraRoi? _runningRoi;

        private CameraTiming? _lastTiming;

        /// <summary>
        /// Frame rates are rounded down to whole Hz. Rates within this of the next whole number count as reaching it,
        /// so that e.g. a 2048-row ROI (100.07 Hz) or a reported 10.000 ms interval give 100 Hz
        /// </summary>
        private const double _frameRateRoundingToleranceHz = 1e-3;

        public ScanControl ScanHead { get; private set; }

        /// <summary>
        /// The camera stream of the current scan. A new stream is created on each scan start and it is null while stopped
        /// </summary>
        public CameraStream? Camera
        {
            get { return _camera; }
            private set { _camera = value; RaisePropertyChanged(nameof(Camera)); }
        }

        /// <summary>
        /// If requested the analog in reader for hardware readback
        /// </summary>
        public AIStream? HardwareRead
        {
            get { return _hardwareRead; }
            private set { _hardwareRead = value; RaisePropertyChanged(nameof(HardwareRead));  }
        }

        /// <summary>
        /// The current mode: Preview is the idle scan with fixed, user-set positions
        /// </summary>
        public MicroscopeMode Mode
        {
            get { return _mode; }
            private set { _mode = value; RaisePropertyChanged(nameof(Mode)); RaisePropertyChanged(nameof(IsRunning)); }
        }

        /// <summary>
        /// Indicates whether a scan is running
        /// </summary>
        public bool IsRunning => Mode != MicroscopeMode.Off;

        /// <summary>
        /// The camera ROI used by all scans unless a scan asks for another one (the ROI step shows the full sensor).
        /// Set with SetCameraRoi, which stores it in the user settings. Takes effect at the next scan start
        /// </summary>
        public CameraRoi Roi => _roi;

        /// <summary>
        /// The ROI of the running scan, null while stopped
        /// </summary>
        public CameraRoi? RunningRoi
        {
            get { return _runningRoi; }
            private set { _runningRoi = value; RaisePropertyChanged(nameof(RunningRoi)); }
        }

        /// <summary>
        /// The readout timing the camera reported the last time it was armed, null before the first scan
        /// </summary>
        public CameraTiming? LastCameraTiming
        {
            get { return _lastTiming; }
            private set { _lastTiming = value; RaisePropertyChanged(nameof(LastCameraTiming)); }
        }

        /// <summary>
        /// The highest frame rate the scan hardware (AO sample rate, galvo sweeps) is allowed to run at, from the user settings.
        /// Smaller ROIs only allow faster scans up to this rate
        /// </summary>
        public static int ScanHardwareMaxFrameRateHz => Math.Max(1, Settings.Default.MaxScanFrameRateHz);

        private static SheetScanLimits? _sheetLimits;

        private static string _sheetLimitsProblem = "";

        /// <summary>
        /// The widest safe sweep of the sheet galvos by frame rate, from the user settings SheetExtentLimits, SheetExtentLimitsSweepsPerFrame
        /// and SweepsPerFrame. If they cannot be read, the old 100 Hz, 6 V limit applies and SheetLimitsProblem says why
        /// </summary>
        public static SheetScanLimits SheetLimits
        {
            get
            {
                if (_sheetLimits == null)
                {
                    int sweepsPerFrame = Math.Max(1, Settings.Default.SweepsPerFrame);
                    try
                    {
                        _sheetLimits = SheetScanLimits.Parse(Settings.Default.SheetExtentLimits, Settings.Default.SheetExtentLimitsSweepsPerFrame, sweepsPerFrame);
                    }
                    catch (Exception ex) when (ex is FormatException || ex is ArgumentException)
                    {
                        _sheetLimitsProblem = $"The SheetExtentLimits setting could not be used ({ex.Message}), so sheets are limited to {SheetScanLimits.FallbackTable} (Hz:V).";
                        _sheetLimits = SheetScanLimits.Parse(SheetScanLimits.FallbackTable, sweepsPerFrame, sweepsPerFrame);
                    }
                }
                return _sheetLimits;
            }
        }

        /// <summary>
        /// Why the stored sheet limits were replaced by the fallback, empty if they were used
        /// </summary>
        public static string SheetLimitsProblem
        {
            get { _ = SheetLimits; return _sheetLimitsProblem; }
        }

        /// <summary>
        /// The highest whole-number frame rate the current sheet extents allow (see SheetLimits)
        /// </summary>
        public int SheetMaxFrameRateHz => SheetLimits.MaxFrameRateHz(ScanHead.MaxSheetExtentVolts);

        /// <summary>
        /// The highest whole-number frame rate for scans with the stored ROI and the current sheet extents (see MaxFrameRateWithSheetsFor)
        /// </summary>
        public int MaxFrameRateHz => MaxFrameRateWithSheetsFor(Roi);

        /// <summary>
        /// The highest camera frame rate (synchronous readout) for an ROI, calculated from the Fusion's readout timing.
        /// The camera's own figure (LastCameraTiming) is shown for comparison but not used as the limit until it has been
        /// checked against the calculation on the rig
        /// </summary>
        public static double CameraMaxFrameRateHz(CameraRoi roi)
        {
            return FusionTiming.MaxFrameRateHz(CameraRoi.Snapped(roi).Height);
        }

        /// <summary>
        /// The highest whole-number frame rate scans with the given ROI may use: limited by the camera readout and the scan hardware
        /// </summary>
        public static int MaxFrameRateFor(CameraRoi roi)
        {
            int camera = Math.Max(1, (int)Math.Floor(CameraMaxFrameRateHz(roi) + _frameRateRoundingToleranceHz));
            return Math.Min(camera, ScanHardwareMaxFrameRateHz);
        }

        /// <summary>
        /// The highest whole-number frame rate scans with the given ROI may use with the current sheet extents:
        /// limited by the camera readout, the scan hardware and the galvo sweep of the widest sheet. 0 if the sheets are too wide for any rate
        /// </summary>
        public int MaxFrameRateWithSheetsFor(CameraRoi roi)
        {
            return Math.Min(MaxFrameRateFor(roi), SheetMaxFrameRateHz);
        }

        /// <summary>
        /// Sets the camera ROI for all following scans and stores it in the user settings
        /// </summary>
        public void SetCameraRoi(CameraRoi roi)
        {
            roi = CameraRoi.Snapped(roi);
            _roi = roi;
            if (!_isDesignInstance)
            {
                Settings.Default.CameraRoiX = roi.X;
                Settings.Default.CameraRoiY = roi.Y;
                Settings.Default.CameraRoiWidth = roi.Width;
                Settings.Default.CameraRoiHeight = roi.Height;
                Settings.Default.Save();
            }
            RaisePropertyChanged(nameof(Roi));
            RaisePropertyChanged(nameof(MaxFrameRateHz));
        }

        private readonly bool _isDesignInstance;

        public Microscope() : this(designInstance: false) { }

        private Microscope(bool designInstance)
        {
            ScanHead = new ScanControl();
            _isDesignInstance = designInstance;
            _roi = LoadRoi();
            ScanHead.PropertyChanged += ScanHead_PropertyChanged;
            // ScanControl does not access hardware on construction so the designer can bind to it.
            // Camera stays null at design time since its display source needs the UI dispatcher set up by App
            if (designInstance)
                return;
            // On first creation of the microscope, zero all analog outputs and set up our piezo controller
            ScanHead.SetAllAOZero();
            PiezoConfig.ConfigurePPC001(Properties.Settings.Default.PiezoSerialNumber);// Set Closed loop, external BNC control and corrected position report on Piezo
        }

        private void ScanHead_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ScanControl.MaxSheetExtentVolts))
            {
                RaisePropertyChanged(nameof(SheetMaxFrameRateHz));
                RaisePropertyChanged(nameof(MaxFrameRateHz));
            }
        }

        /// <summary>
        /// The ROI stored in the user settings, or the default if it is not usable
        /// </summary>
        private static CameraRoi LoadRoi()
        {
            try
            {
                var stored = new CameraRoi(Settings.Default.CameraRoiX, Settings.Default.CameraRoiY, Settings.Default.CameraRoiWidth, Settings.Default.CameraRoiHeight);
                return stored.IsValid ? stored : CameraRoi.Default;
            }
            catch (Exception)
            {
                return CameraRoi.Default;
            }
        }

        /// <summary>
        /// Creates a stand-in for the XAML designer that never touches the DAQ boards, piezo or camera.
        /// Do not start scans on this instance
        /// </summary>
        internal static Microscope CreateDesignInstance()
        {
            return new Microscope(designInstance: true);
        }

        /// <summary>
        /// The number of analog-in samples averaged into one read-back sample. It divides the samples per frame,
        /// so that read-back sample n covers z samples n * HardwareReadSamplesToAverage onwards and every frame
        /// spans a whole number of read-back samples
        /// </summary>
        public static int HardwareReadSamplesToAverage => Settings.Default.SamplesPerFrame % 10 == 0 ? 10 : 1;

        /// <summary>
        /// Starts the idle scan with fixed, user-set positions
        /// </summary>
        /// <param name="frameRateHz">The camera frame rate, at most MaxFrameRateWithSheetsFor the ROI</param>
        /// <param name="hardware_ai_processor">If not null, consumer of the piezo read-back during the scan</param>
        /// <param name="roi">The camera ROI for this scan only, or null for the stored ROI</param>
        public void StartIdleScan(int frameRateHz, IAnalogProcessor<Tuple<long, double>>? hardware_ai_processor=null, CameraRoi? roi = null)
        {
            StartScan(frameRateHz, roi ?? Roi, hardware_ai_processor, camera => camera.SetNominalFrameRate(frameRateHz),
                () => ScanHead.StartIdleScan(frameRateHz), MicroscopeMode.Preview);
        }

        /// <summary>
        /// Starts a volume scan. The camera tags each frame with its plane within the volume
        /// </summary>
        /// <param name="scanParams">The scan parameters</param>
        /// <param name="hardware_ai_processor">If not null, consumer of the piezo read-back during the scan</param>
        /// <param name="frameSink">If not null, receives every camera frame in order (e.g. to save it) and the microscope reports Recording mode</param>
        /// <param name="cameraBufferFrames">Frames in the camera's ring buffer, which absorbs stalls of the frame sink</param>
        public void StartVolumeScan(VolumeScanParams scanParams, IAnalogProcessor<Tuple<long, double>>? hardware_ai_processor = null,
            IFrameSink? frameSink = null, int cameraBufferFrames = CameraStream.DefaultBufferFrames)
        {
            StartScan(scanParams.CameraFrameRate, Roi, hardware_ai_processor,
                camera =>
                {
                    camera.ConfigureVolumeScan(scanParams.FramesPerVolume, scanParams.CameraFrameRate);
                    camera.BufferFrames = cameraBufferFrames;
                    camera.FrameSink = frameSink;
                },
                () => ScanHead.StartZScan(scanParams), frameSink != null ? MicroscopeMode.Recording : MicroscopeMode.VolumeScan);
        }

        /// <summary>
        /// Arms the camera, starts the optional analog-in reads and then the scan head, whose counter triggers everything.
        /// On failure all hardware that was started is stopped again
        /// </summary>
        private void StartScan(int frameRateHz, CameraRoi roi, IAnalogProcessor<Tuple<long, double>>? hardware_ai_processor, Action<CameraStream>? configureCamera,
            Action startScanHead, MicroscopeMode mode)
        {
            if (IsRunning)
                throw new InvalidOperationException("Cannot start new scan while microscope is running");
            int maxFrameRate = MaxFrameRateWithSheetsFor(roi);
            if (frameRateHz > maxFrameRate)
                throw new FrameRateTooHighException(frameRateHz, maxFrameRate);
            try
            {
                Camera = new CameraStream(roi);
                configureCamera?.Invoke(Camera);
                // Camera has to be armed before the scanhead starts the trigger counter
                Camera.Start();
                LastCameraTiming = Camera.Timing;
                RunningRoi = Camera.Roi;
                if (hardware_ai_processor != null)
                {
                    // TODO: It is not ideal that we compute sampleRate in multiple places. Ideally this should be queriable from ScanControl, which however currently only computes this value after starting!
                    int sampleRate = Settings.Default.SamplesPerFrame * frameRateHz;
                    _analogProcessor = hardware_ai_processor;
                    HardwareRead = new AIStream(4 * sampleRate, HardwareReadSamplesToAverage, true);
                    // Start our analog in reads before starting the scan head as they wait on the same trigger as the camera
                    _analogProcessor.Start(HardwareRead.HardwareStream);
                    HardwareRead.Start(sampleRate);
                }
                startScanHead();
            }
            catch (Exception)
            {
                // Report the original failure rather than one from cleaning up after it
                try { StopHardware(); }
                catch (Exception) { }
                throw;
            }
            Mode = mode;
        }

        public void Stop()
        {
            if (!IsRunning)
                return;
            StopHardware();
            Mode = MicroscopeMode.Off;
        }

        /// <summary>
        /// Stops and releases everything a scan started. Safe to call on partially started scans
        /// </summary>
        private void StopHardware()
        {
            _analogProcessor?.Stop();
            _analogProcessor = null;
            Camera?.Stop();
            HardwareRead?.Stop();
            ScanHead.Stop();
            ScanHead.SetAllAOZero();
            HardwareRead?.Dispose();
            HardwareRead = null;
            Camera?.Dispose();
            Camera = null;
            RunningRoi = null;
        }

        #region IDisposable
        private bool disposedValue;

        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    Stop();
                    ScanHead.Dispose();
                }
                disposedValue = true;
            }
        }

        public void Dispose()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        #endregion
    }
}
