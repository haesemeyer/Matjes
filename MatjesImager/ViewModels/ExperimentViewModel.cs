using MatjesImager.Hardware;
using MatjesImager.Properties;
using MatjesUtils;
using System;
using System.Collections.Generic;
using System.Configuration;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Windows.Threading;

namespace MatjesImager.ViewModels
{
    /// <summary>
    /// Workflow step 5: runs an experiment with the accepted volume scan and saves it. Each experiment gets its own folder
    /// in the destination, named by start time and experiment name, holding
    /// <list type="bullet">
    /// <item>experiment.json: what was entered, the scan configuration, file layout, counts and a snapshot of all settings.
    /// Written at the start and updated at the end, so that a crash still leaves a record</item>
    /// <item>volumes/: the kept planes as 16-bit TIFFs, planes of each volume in order (Suite2P: nplanes = kept planes,
    /// fs = volume rate) and frames.tsv, which lists camera frame, volume, plane and camera time of every page</item>
    /// <item>piezo_readback.f32: the piezo position monitor during the whole run</item>
    /// </list>
    /// Stimulus delivery and tail recording are not connected yet
    /// </summary>
    public class ExperimentViewModel : StepViewModel
    {
        #region Constants

        public const string SubjectTypeZebrafish = "Zebrafish";

        public const string MetadataFileName = "experiment.json";

        public const string VolumesFolderName = "volumes";

        public const string VolumeFilePrefix = "volumes";

        public const string ReadbackFileName = "piezo_readback.f32";

        /// <summary>
        /// Free disk space required on top of the expected data
        /// </summary>
        private const double _diskReserveFraction = 0.05;

        private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(250);

        #endregion

        #region Members

        private Microscope lightSheet => App.LightSheet;

        private readonly VolumeScanViewModel _volumeScan;

        private string _experimentName = "";

        private string _experimenter = "";

        private DateTime? _dateOfBirth = null;

        private string _genotype = "";

        private string _comment = "";

        private string _destinationFolder = "";

        private double _durationMinutes = 10;

        private string _statusMessage = "";

        private string _warning = "";

        private int _displayPlane = 0;

        private readonly DispatcherTimer _pollTimer;

        /// <summary>
        /// Everything that belongs to a running or finishing experiment, null otherwise
        /// </summary>
        private Run? _run;

        private bool _isFinishing = false;

        private string _lastRunFolder = "";

        private long _lastBytes = 0;

        private DateTime _lastPollTime;

        private double _writeRateMBps = 0;

        private double _imageScaleMin = 0;

        private double _imageScaleMax = ushort.MaxValue;

        #endregion

        /// <summary>
        /// A running experiment: what was entered, the scan, the writers and how it ended
        /// </summary>
        private sealed class Run
        {
            public required string Folder { get; init; }
            public required DateTimeOffset StartTime { get; init; }
            public DateTimeOffset? EndTime { get; set; }
            public string Outcome { get; set; } = "running";
            public required VolumeScanConfig Config { get; init; }
            public required CameraRoi Roi { get; init; }
            public required long VolumesToSave { get; init; }
            public required VolumeStackWriter Writer { get; init; }
            public required PiezoReadbackFileWriter Readback { get; init; }
            public required ExperimentRecorder Recorder { get; init; }
            public required Dictionary<string, object?> Entered { get; init; }
            public required Dictionary<string, object?> Scan { get; init; }
            public CameraTiming? CameraTiming { get; set; }
            /// <summary>The frame and sample rates the hardware actually generated, 0 if unknown</summary>
            public double ActualFrameRateHz { get; set; }
            public double ActualSampleRateHz { get; set; }
            public int MissedTriggers { get; set; }
            public long CameraLostFrames { get; set; }
        }

        public ExperimentViewModel(VolumeScanViewModel volumeScan) : base(5, "Experiment", MicroscopeMode.VolumeScan)
        {
            _volumeScan = volumeScan;
            _volumeScan.ConfigAccepted += VolumeScan_ConfigAccepted;
            _volumeScan.PropertyChanged += VolumeScan_PropertyChanged;
            _pollTimer = new DispatcherTimer { Interval = _pollInterval };
            _pollTimer.Tick += PollTimer_Tick;
            if (!IsInDesignMode)
            {
                _destinationFolder = Settings.Default.ExperimentDestination ?? "";
                _experimenter = Settings.Default.ExperimentExperimenter ?? "";
            }
            UpdateState();
        }

        #region Properties: what is entered

        public string ExperimentName
        {
            get { return _experimentName; }
            set { _experimentName = value ?? ""; RaisePropertyChanged(nameof(ExperimentName)); InputsChanged(); }
        }

        public string Experimenter
        {
            get { return _experimenter; }
            set { _experimenter = value ?? ""; RaisePropertyChanged(nameof(Experimenter)); InputsChanged(); }
        }

        /// <summary>
        /// The subject's date of birth (for zebrafish: the day of fertilization)
        /// </summary>
        public DateTime? DateOfBirth
        {
            get { return _dateOfBirth; }
            set
            {
                _dateOfBirth = value?.Date;
                RaisePropertyChanged(nameof(DateOfBirth));
                RaisePropertyChanged(nameof(AgeText));
                InputsChanged();
            }
        }

        /// <summary>
        /// Age today in days (days post fertilization for zebrafish)
        /// </summary>
        public int? AgeDays => DateOfBirth.HasValue ? (DateTime.Today - DateOfBirth.Value).Days : null;

        public string AgeText => AgeDays.HasValue ? $"{AgeDays} dpf" : "";

        /// <summary>
        /// Fixed for now
        /// </summary>
        public string SubjectType => SubjectTypeZebrafish;

        /// <summary>
        /// Optional genotype or transgenic line
        /// </summary>
        public string Genotype
        {
            get { return _genotype; }
            set { _genotype = value ?? ""; RaisePropertyChanged(nameof(Genotype)); }
        }

        /// <summary>
        /// Optional free-text comment
        /// </summary>
        public string Comment
        {
            get { return _comment; }
            set { _comment = value ?? ""; RaisePropertyChanged(nameof(Comment)); }
        }

        /// <summary>
        /// The folder in which each experiment creates its own folder. Remembered in the user settings
        /// </summary>
        public string DestinationFolder
        {
            get { return _destinationFolder; }
            set { _destinationFolder = value?.Trim() ?? ""; RaisePropertyChanged(nameof(DestinationFolder)); RaisePropertyChanged(nameof(FreeDiskGB)); InputsChanged(); }
        }

        /// <summary>
        /// How long to record. The experiment stops by itself after the corresponding number of volumes, or earlier with Stop
        /// </summary>
        public double DurationMinutes
        {
            get { return _durationMinutes; }
            set { _durationMinutes = value; RaisePropertyChanged(nameof(DurationMinutes)); InputsChanged(); }
        }

        #endregion

        #region Properties: scan and data estimates

        /// <summary>
        /// The volume scan accepted in step 4, null if there is none
        /// </summary>
        public VolumeScanConfig? Config => _volumeScan.AcceptedConfig;

        /// <summary>
        /// Indicates that the accepted volume scan still matches the volume scan settings, calibration and ROI
        /// </summary>
        public bool HasValidConfig => Config != null && _volumeScan.State == StepState.Done;

        public double VolumeRateHz => Config == null ? 0 : (double)Config.ScanParams.CameraFrameRate / Config.ScanParams.FramesPerVolume;

        public int NumPlanes => Config?.NumPlanes ?? 0;

        /// <summary>
        /// The number of volumes the experiment saves
        /// </summary>
        public long VolumesToSave => Config == null || !(DurationMinutes > 0) ? 0 : Math.Max(1, (long)Math.Ceiling(DurationMinutes * 60 * VolumeRateHz));

        /// <summary>
        /// The image size of the saved frames: the camera ROI
        /// </summary>
        public CameraRoi ImageRoi => IsInDesignMode ? CameraRoi.Default : CameraRoi.Snapped(lightSheet.Roi);

        /// <summary>
        /// The rate at which saved frames have to be written, in MB/s
        /// </summary>
        public double DataRateMBps => NumPlanes * VolumeRateHz * Tiff16Writer.PageBytes(ImageRoi.Width, ImageRoi.Height) / 1e6;

        /// <summary>
        /// The expected size of the saved volumes in GB
        /// </summary>
        public double ExpectedDataGB => (double)VolumesToSave * NumPlanes * Tiff16Writer.PageBytes(ImageRoi.Width, ImageRoi.Height) / 1e9;

        /// <summary>
        /// Free space on the destination drive in GB, NaN if unknown
        /// </summary>
        public double FreeDiskGB
        {
            get
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(DestinationFolder) || !Path.IsPathRooted(DestinationFolder))
                        return double.NaN;
                    var root = Path.GetPathRoot(Path.GetFullPath(DestinationFolder));
                    if (string.IsNullOrEmpty(root))
                        return double.NaN;
                    return new DriveInfo(root).AvailableFreeSpace / 1e9;
                }
                catch (Exception)
                {
                    return double.NaN;
                }
            }
        }

        /// <summary>
        /// Seconds of writing the frame buffer can absorb if the disk stalls completely
        /// </summary>
        public double BufferSeconds => DataRateMBps > 0 ? Settings.Default.RecordingBufferMegabytes * 1.048576 / DataRateMBps : 0;

        /// <summary>
        /// Why the experiment cannot start, empty if it can
        /// </summary>
        public string SetupProblem
        {
            get
            {
                if (Config == null)
                    return "Accept a volume scan (step 4) first.";
                if (_volumeScan.State != StepState.Done)
                    return "The volume scan (step 4) no longer matches its settings, calibration or camera ROI. Test and accept it again.";
                if (Config.ScanParams.CameraFrameRate > lightSheet.MaxFrameRateHz)
                    return $"The scan runs at {Config.ScanParams.CameraFrameRate} Hz, the camera ROI and sheet extents now allow at most {lightSheet.MaxFrameRateHz} Hz. Narrow the sheets (step 1) to at most {Microscope.SheetLimits.MaxExtentVolts(Config.ScanParams.CameraFrameRate):F2} V or test and accept a slower scan.";
                if (string.IsNullOrWhiteSpace(ExperimentName))
                    return "Enter an experiment name.";
                if (string.IsNullOrWhiteSpace(Experimenter))
                    return "Enter the experimenter.";
                if (!DateOfBirth.HasValue)
                    return "Enter the date of birth.";
                if (DateOfBirth.Value > DateTime.Today)
                    return "The date of birth is in the future.";
                if (string.IsNullOrWhiteSpace(DestinationFolder))
                    return "Choose a destination folder.";
                if (!Path.IsPathRooted(DestinationFolder))
                    return "The destination has to be a full path.";
                if (!(DurationMinutes > 0))
                    return "The duration has to be positive.";
                double free = FreeDiskGB;
                if (!double.IsNaN(free) && free < ExpectedDataGB * (1 + _diskReserveFraction))
                    return $"The destination drive has {free:F1} GB free, the experiment needs about {ExpectedDataGB:F1} GB.";
                return "";
            }
        }

        public bool CanStart => SetupProblem == "" && !IsRecording && !IsFinishing;

        #endregion

        #region Properties: running experiment

        public bool IsRecording => _run != null && !_isFinishing;

        /// <summary>
        /// The run stopped and the remaining frames are being written
        /// </summary>
        public bool IsFinishing
        {
            get { return _isFinishing; }
            private set
            {
                _isFinishing = value;
                RaisePropertyChanged(nameof(IsFinishing));
                RaisePropertyChanged(nameof(IsRecording));
                RaisePropertyChanged(nameof(IsIdle));
                RaisePropertyChanged(nameof(CanStart));
                RaisePropertyChanged(nameof(LocksNavigation));
            }
        }

        /// <summary>
        /// Neither recording nor finishing, so the inputs can be changed
        /// </summary>
        public bool IsIdle => _run == null;

        /// <summary>
        /// The step list is locked while an experiment runs or finishes
        /// </summary>
        public override bool LocksNavigation => _run != null;

        /// <summary>
        /// The folder of the running or last experiment
        /// </summary>
        public string RunFolder
        {
            get { return _lastRunFolder; }
            private set { _lastRunFolder = value; RaisePropertyChanged(nameof(RunFolder)); }
        }

        public string StatusMessage
        {
            get { return _statusMessage; }
            private set { _statusMessage = value; RaisePropertyChanged(nameof(StatusMessage)); }
        }

        /// <summary>
        /// Problems with the running experiment's data, such as blank pages or missed camera triggers
        /// </summary>
        public string Warning
        {
            get { return _warning; }
            private set { _warning = value; RaisePropertyChanged(nameof(Warning)); }
        }

        public double Progress => _run == null ? 0 : (double)_run.Recorder.VolumesSaved / _run.VolumesToSave;

        public string ProgressText
        {
            get
            {
                if (_run == null)
                    return "";
                var elapsed = DateTimeOffset.Now - _run.StartTime;
                return $"{_run.Recorder.VolumesSaved} of {_run.VolumesToSave} volumes, {elapsed:hh\\:mm\\:ss} elapsed";
            }
        }

        public double WriteRateMBps
        {
            get { return _writeRateMBps; }
            private set { _writeRateMBps = value; RaisePropertyChanged(nameof(WriteRateMBps)); }
        }

        /// <summary>
        /// Frames waiting for the disk
        /// </summary>
        public long Backlog => _run?.Writer.Backlog ?? 0;

        /// <summary>
        /// Fill of the frame buffer, 0 to 1
        /// </summary>
        public double BacklogFraction => _run == null ? 0 : (double)_run.Writer.Backlog / _run.Writer.MaxBufferedFrames;

        public long BlankPages => _run?.Writer.BlankPages ?? 0;

        public int MissedTriggers => lightSheet.Camera?.MissedFrames ?? 0;

        /// <summary>
        /// The kept plane shown on the live image, 0 is the first kept plane
        /// </summary>
        public int DisplayPlane
        {
            get { return _displayPlane; }
            set
            {
                _displayPlane = Math.Clamp(value, 0, Math.Max(0, NumPlanes - 1));
                RaisePropertyChanged(nameof(DisplayPlane));
                RaisePropertyChanged(nameof(DisplayPlaneMicrons));
                if (_run != null && lightSheet.Camera != null)
                    lightSheet.Camera.DisplayPlane = _run.Config.FirstPlane + _displayPlane;
            }
        }

        public int MaxDisplayPlane => Math.Max(0, NumPlanes - 1);

        public double DisplayPlaneMicrons
        {
            get
            {
                var config = Config;
                if (config == null)
                    return double.NaN;
                int plane = config.FirstPlane + Math.Clamp(_displayPlane, 0, Math.Max(0, config.NumPlanes - 1));
                return plane < config.PlanePositionsMicrons.Count ? config.PlanePositionsMicrons[plane] : double.NaN;
            }
        }

        #endregion

        #region Methods

        /// <summary>
        /// Creates the experiment folder and its files and starts the volume scan that saves the kept planes
        /// </summary>
        public void Start()
        {
            if (IsInDesignMode)
                return;
            if (!CanStart)
            {
                StatusMessage = SetupProblem;
                return;
            }
            var config = Config!;
            long volumesToSave = VolumesToSave;
            var roi = ImageRoi;
            var startTime = DateTimeOffset.Now;
            Warning = "";
            Run? run = null;
            try
            {
                Settings.Default.ExperimentDestination = DestinationFolder;
                Settings.Default.ExperimentExperimenter = Experimenter.Trim();
                Settings.Default.Save();
                string folder = CreateRunFolder(DestinationFolder, startTime, ExperimentName);
                string volumesFolder = Path.Combine(folder, VolumesFolderName);
                Directory.CreateDirectory(volumesFolder);
                var writer = new VolumeStackWriter(volumesFolder, VolumeFilePrefix, roi.Width, roi.Height, config.NumPlanes,
                    (long)Settings.Default.RecordingMaxFileMegabytes * 1024 * 1024, (long)Settings.Default.RecordingBufferMegabytes * 1024 * 1024);
                PiezoReadbackFileWriter? readback = null;
                try
                {
                    readback = new PiezoReadbackFileWriter(Path.Combine(folder, ReadbackFileName));
                }
                catch (Exception)
                {
                    writer.Dispose();
                    throw;
                }
                run = new Run
                {
                    Folder = folder,
                    StartTime = startTime,
                    Config = config,
                    Roi = roi,
                    VolumesToSave = volumesToSave,
                    Writer = writer,
                    Readback = readback,
                    Recorder = new ExperimentRecorder(writer, config, volumesToSave),
                    Entered = EnteredValues(startTime),
                    Scan = ScanValues(config),
                };
                RunFolder = folder;
                // Written before the scan starts so that even a crash leaves a record of what was meant to happen
                WriteMetadata(run);
            }
            catch (Exception ex)
            {
                if (run != null)
                    CloseWriters(run);
                StatusMessage = $"Could not create the experiment files: {ex.Message}";
                return;
            }
            try
            {
                lightSheet.StartVolumeScan(config.ScanParams, run.Readback, run.Recorder, Math.Max(8, Settings.Default.RecordingCameraBufferFrames));
                run.CameraTiming = lightSheet.LastCameraTiming;
                run.ActualFrameRateHz = lightSheet.ScanHead.ActualFrameRateHz;
                run.ActualSampleRateHz = lightSheet.ScanHead.ActualSampleRateHz;
                if (lightSheet.RunningRoi is CameraRoi applied && (applied.Width != roi.Width || applied.Height != roi.Height))
                    throw new InvalidOperationException($"The camera applied a {applied.Width} x {applied.Height} ROI instead of {roi.Width} x {roi.Height}.");
            }
            catch (Exception ex)
            {
                try { lightSheet.Stop(); }
                catch (Exception) { }
                run.Outcome = $"failed to start: {ex.Message}";
                run.EndTime = DateTimeOffset.Now;
                CloseWriters(run);
                TryWriteMetadata(run);
                StatusMessage = $"Could not start the experiment: {ex.Message}";
                return;
            }
            _run = run;
            var camera = lightSheet.Camera!;
            camera.ImageScaleMin = _imageScaleMin;
            camera.ImageScaleMax = _imageScaleMax;
            DisplayPlane = _displayPlane;
            _lastBytes = 0;
            _lastPollTime = DateTime.Now;
            WriteRateMBps = 0;
            RaiseRunChanged();
            _pollTimer.Start();
            StatusMessage = $"Recording {volumesToSave} volumes to {run.Folder}.";
        }

        /// <summary>
        /// Stops the running experiment early. All frames recorded so far are saved
        /// </summary>
        public void Stop()
        {
            if (IsRecording)
                _ = FinishAsync("stopped by user");
        }

        /// <summary>
        /// Sets the display scaling from the pixel value distribution of the latest frame
        /// </summary>
        public void AutoContrast()
        {
            var camera = lightSheet.Camera;
            using var frame = camera?.CopyLatestRawFrame();
            if (camera == null || frame == null)
                return;
            var (low, high) = PreviewViewModel.AutoContrastRange(frame);
            camera.ImageScaleMin = low;
            camera.ImageScaleMax = high;
        }

        /// <summary>
        /// Stops the scan, writes what is still queued, closes the files and completes the metadata
        /// </summary>
        private async System.Threading.Tasks.Task FinishAsync(string outcome)
        {
            var run = _run;
            if (run == null || IsFinishing)
                return;
            _pollTimer.Stop();
            IsFinishing = true;
            StopScan(run, outcome);
            StatusMessage = $"Writing the remaining {run.Writer.Backlog} frames...";
            await System.Threading.Tasks.Task.Run(() =>
            {
                CloseWriters(run);
                TryWriteMetadata(run);
            });
            _run = null;
            IsFinishing = false;
            RaiseRunChanged();
            ReportOutcome(run);
        }

        /// <summary>
        /// Stops the scan and records how the run ended. The writers keep running
        /// </summary>
        private void StopScan(Run run, string outcome)
        {
            run.MissedTriggers = lightSheet.Camera?.MissedFrames ?? run.MissedTriggers;
            run.CameraLostFrames = lightSheet.Camera?.LostFrames ?? run.CameraLostFrames;
            if (lightSheet.Camera != null)
            {
                _imageScaleMin = lightSheet.Camera.ImageScaleMin;
                _imageScaleMax = lightSheet.Camera.ImageScaleMax;
            }
            try
            {
                if (lightSheet.Mode == MicroscopeMode.Recording)
                    lightSheet.Stop();
            }
            catch (Exception ex)
            {
                outcome += $" (stopping the scan failed: {ex.Message})";
            }
            run.Outcome = outcome;
            run.EndTime = DateTimeOffset.Now;
        }

        private static void CloseWriters(Run run)
        {
            try { run.Writer.Dispose(); }
            catch (Exception) { }
            try { run.Readback.Dispose(); }
            catch (Exception) { }
        }

        private void ReportOutcome(Run run)
        {
            var problems = DataProblems(run);
            if (run.Writer.Error != null)
                problems.Insert(0, $"writing failed: {run.Writer.Error.Message}");
            string saved = $"Saved {run.Recorder.VolumesSaved} volumes ({run.Writer.NumFiles} files) to {run.Folder}.";
            StatusMessage = $"Experiment {run.Outcome}. {saved}";
            Warning = problems.Count > 0 ? "Check the data: " + string.Join("; ", problems) + "." : "";
        }

        /// <summary>
        /// Data problems of a run, for the warning line
        /// </summary>
        private List<string> DataProblems(Run run)
        {
            var problems = new List<string>();
            long blanks = run.Writer.BlankPages;
            if (blanks > 0)
                problems.Add($"{blanks} blank pages ({run.Writer.LostFrames} frames lost in the camera buffer, {run.Writer.DroppedFrames} dropped because the disk did not keep up)");
            if (run.MissedTriggers > 0)
                problems.Add($"the camera missed about {run.MissedTriggers} triggers, which shifts the plane assignment of later frames");
            if (run.Recorder.OutOfOrderFrames > 0)
                problems.Add($"{run.Recorder.OutOfOrderFrames} frame numbers were skipped (saved as blank pages)");
            if (run.Recorder.RepeatedFrames > 0)
                problems.Add($"{run.Recorder.RepeatedFrames} frames arrived twice or out of order and were ignored");
            if (run.Readback.MissingSamples > 0 || run.Readback.Error != null)
                problems.Add("piezo read-back samples were lost" + (run.Readback.Error != null ? $" ({run.Readback.Error.Message})" : ""));
            return problems;
        }

        private void PollTimer_Tick(object? sender, EventArgs e)
        {
            var run = _run;
            if (run == null || IsFinishing)
            {
                _pollTimer.Stop();
                return;
            }
            var now = DateTime.Now;
            long bytes = run.Writer.BytesWritten;
            double seconds = (now - _lastPollTime).TotalSeconds;
            if (seconds >= 1)
            {
                WriteRateMBps = (bytes - _lastBytes) / seconds / 1e6;
                _lastBytes = bytes;
                _lastPollTime = now;
            }
            run.MissedTriggers = lightSheet.Camera?.MissedFrames ?? run.MissedTriggers;
            run.CameraLostFrames = lightSheet.Camera?.LostFrames ?? run.CameraLostFrames;
            RaiseProgressChanged();
            var problems = DataProblems(run);
            Warning = problems.Count > 0 ? string.Join("; ", problems) + "." : "";
            if (run.Writer.Error != null)
                _ = FinishAsync($"stopped: writing failed ({run.Writer.Error.Message})");
            else if (lightSheet.Mode != MicroscopeMode.Recording)
                _ = FinishAsync("stopped: the scan stopped unexpectedly");
            else if (run.Recorder.IsComplete)
                _ = FinishAsync("completed");
        }

        /// <summary>
        /// Creates destination\yyyyMMdd_HHmmss_name, with a counter appended if it exists
        /// </summary>
        private static string CreateRunFolder(string destination, DateTimeOffset start, string name)
        {
            Directory.CreateDirectory(destination);
            string baseName = $"{start:yyyyMMdd_HHmmss}_{SafeFileName(name)}";
            string folder = Path.Combine(destination, baseName);
            for (int i = 2; Directory.Exists(folder); i++)
                folder = Path.Combine(destination, $"{baseName}_{i}");
            Directory.CreateDirectory(folder);
            return folder;
        }

        /// <summary>
        /// The name with characters that are not allowed or awkward in file names replaced by underscores
        /// </summary>
        public static string SafeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var chars = name.Trim().Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '_' : c).ToArray();
            string safe = new string(chars).Trim('.', '_');
            if (safe.Length > 60)
                safe = safe.Substring(0, 60);
            return safe.Length == 0 ? "experiment" : safe;
        }

        #endregion

        #region Metadata

        private Dictionary<string, object?> EnteredValues(DateTimeOffset start)
        {
            return new Dictionary<string, object?>
            {
                ["experiment"] = new Dictionary<string, object?>
                {
                    ["name"] = ExperimentName.Trim(),
                    ["experimenter"] = Experimenter.Trim(),
                    ["comment"] = Comment,
                },
                ["subject"] = new Dictionary<string, object?>
                {
                    ["type"] = SubjectType,
                    ["date_of_birth"] = DateOfBirth?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["age_days_at_start"] = DateOfBirth.HasValue ? (start.Date - DateOfBirth.Value.Date).Days : null,
                    ["genotype"] = Genotype.Trim(),
                },
            };
        }

        private Dictionary<string, object?> ScanValues(VolumeScanConfig config)
        {
            var p = config.ScanParams;
            var head = lightSheet.ScanHead;
            var keptPositions = Enumerable.Range(config.FirstPlane, config.NumPlanes).Select(i => config.PlanePositionsMicrons[i]).ToArray();
            return new Dictionary<string, object?>
            {
                ["camera_frame_rate_hz"] = p.CameraFrameRate,
                ["frames_per_volume"] = p.FramesPerVolume,
                ["volume_rate_hz"] = (double)p.CameraFrameRate / p.FramesPerVolume,
                ["kept_planes"] = new Dictionary<string, object?>
                {
                    ["first_frame_in_volume"] = config.FirstPlane,
                    ["last_frame_in_volume"] = config.LastPlane,
                    ["count"] = config.NumPlanes,
                    ["positions_um"] = keptPositions,
                    ["note"] = "Only frames on the linear part of the piezo sawtooth are kept, so there are fewer planes than frames per volume. Positions are the piezo read-back measured when the scan was accepted",
                },
                ["frame_positions_um"] = config.PlanePositionsMicrons.ToArray(),
                ["piezo_start_um"] = p.StartMicrons,
                ["piezo_depth_um"] = p.DepthMicrons,
                ["piezo_end_um"] = p.StartMicrons + p.DepthMicrons,
                ["piezo_sawtooth_shape"] = Settings.Default.PiezoSawtoothShape,
                ["sheet_names"] = new Dictionary<string, object?>
                {
                    ["sheet1"] = SheetNames.Sheet1,
                    ["sheet2"] = SheetNames.Sheet2,
                },
                ["sheets_volts"] = new Dictionary<string, object?>
                {
                    ["sheet1_left"] = head.Sheet1LeftVolts,
                    ["sheet1_right"] = head.Sheet1RightVolts,
                    ["sheet2_left"] = head.Sheet2LeftVolts,
                    ["sheet2_right"] = head.Sheet2RightVolts,
                },
                ["z_calibration"] = new Dictionary<string, object?>
                {
                    ["sheet1"] = ConverterValues(p.ZConverterSheet1),
                    ["sheet2"] = ConverterValues(p.ZConverterSheet2),
                },
            };
        }

        private static Dictionary<string, object?> ConverterValues(IConvertZPosition converter)
        {
            var values = new Dictionary<string, object?>
            {
                ["type"] = converter.GetType().Name,
                ["v_min"] = converter.V_Min,
                ["v_max"] = converter.V_Max,
            };
            if (converter is LinearZConverter linear)
            {
                values["slope_volts_per_um"] = linear.Slope;
                values["offset_volts"] = linear.Offset;
            }
            return values;
        }

        private static Dictionary<string, object?> SettingsSnapshot()
        {
            var values = new SortedDictionary<string, object?>(StringComparer.Ordinal);
            foreach (SettingsProperty property in Settings.Default.Properties)
            {
                try { values[property.Name] = Settings.Default[property.Name]; }
                catch (Exception) { values[property.Name] = null; }
            }
            return new Dictionary<string, object?>(values);
        }

        private Dictionary<string, object?> Metadata(Run run)
        {
            var assembly = Assembly.GetExecutingAssembly();
            string version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString() ?? "";
            int samplesPerFrame = Settings.Default.SamplesPerFrame;
            int averaged = Microscope.HardwareReadSamplesToAverage;
            int frameRate = run.Config.ScanParams.CameraFrameRate;
            // The hardware runs at a whole divisor of its timebase, which can be slightly off the requested whole-number rate
            double actualFrameRate = run.ActualFrameRateHz > 0 ? run.ActualFrameRateHz : frameRate;
            double actualSampleRate = run.ActualSampleRateHz > 0 ? run.ActualSampleRateHz : (double)samplesPerFrame * frameRate;
            double volumeRate = actualFrameRate / run.Config.ScanParams.FramesPerVolume;
            var metadata = new Dictionary<string, object?>
            {
                ["format_version"] = 1,
                ["software"] = new Dictionary<string, object?> { ["name"] = "MatjesImager", ["version"] = version, ["computer"] = Environment.MachineName },
                ["run"] = new Dictionary<string, object?>
                {
                    ["folder"] = Path.GetFileName(run.Folder),
                    ["start_time"] = run.StartTime.ToString("o", CultureInfo.InvariantCulture),
                    ["end_time"] = run.EndTime?.ToString("o", CultureInfo.InvariantCulture),
                    ["duration_s"] = run.EndTime.HasValue ? (run.EndTime.Value - run.StartTime).TotalSeconds : null,
                    ["outcome"] = run.Outcome,
                    ["planned_volumes"] = run.VolumesToSave,
                    ["planned_duration_s"] = run.VolumesToSave / volumeRate,
                },
            };
            foreach (var entry in run.Entered)
                metadata[entry.Key] = entry.Value;
            var imaging = new Dictionary<string, object?>
            {
                ["camera_roi"] = new Dictionary<string, object?> { ["x"] = run.Roi.X, ["y"] = run.Roi.Y, ["width"] = run.Roi.Width, ["height"] = run.Roi.Height },
                ["camera_timing"] = run.CameraTiming == null ? null : new Dictionary<string, object?>
                {
                    ["readout_time_s"] = run.CameraTiming.ReadoutTimeSeconds,
                    ["min_trigger_interval_s"] = run.CameraTiming.MinTriggerIntervalSeconds,
                    ["line_interval_s"] = run.CameraTiming.LineIntervalSeconds,
                },
                ["pixel_type"] = "uint16",
                ["actual_camera_frame_rate_hz"] = actualFrameRate,
                ["actual_volume_rate_hz"] = volumeRate,
                ["actual_sample_rate_hz"] = actualSampleRate,
            };
            foreach (var entry in run.Scan)
                imaging[entry.Key] = entry.Value;
            metadata["imaging"] = imaging;
            metadata["laser"] = null; // Not connected yet
            metadata["stimulus"] = null; // Not connected yet
            metadata["behavior"] = null; // Not connected yet
            metadata["files"] = new Dictionary<string, object?>
            {
                ["volumes"] = new Dictionary<string, object?>
                {
                    ["folder"] = VolumesFolderName,
                    ["pattern"] = $"{VolumeFilePrefix}_####.tif",
                    ["format"] = "uncompressed multi-page TIFF, uint16 little-endian, one frame per page",
                    ["page_order"] = "page = volume * planes_per_volume + plane; plane 0 is the first kept plane. Files are split at whole volumes",
                    ["planes_per_volume"] = run.Config.NumPlanes,
                    ["volumes_per_file"] = run.Writer.VolumesPerFile,
                    ["frame_log"] = $"{VolumesFolderName}/{VolumeStackWriter.FrameLogName}",
                    ["frame_log_note"] = "Tab-separated, one line per page: camera frame number since scan start, volume, plane, camera timestamp and status (ok, lost = overwritten in the camera buffer, dropped = disk too slow). Lost and dropped frames are blank pages",
                },
                ["piezo_readback"] = new Dictionary<string, object?>
                {
                    ["file"] = ReadbackFileName,
                    ["format"] = "raw float32 little-endian, volts; NaN where samples were lost",
                    ["sample_rate_hz"] = actualSampleRate / averaged,
                    ["samples_per_frame"] = (double)samplesPerFrame / averaged,
                    ["um_per_volt"] = Settings.Default.PiezoRangeMicrons / Settings.Default.PiezoMaxVolts,
                    ["alignment"] = "sample k starts with scan output sample k * averaged_samples; frame f spans samples f * samples_per_frame to (f + 1) * samples_per_frame",
                    ["averaged_samples"] = averaged,
                },
            };
            metadata["suite2p"] = new Dictionary<string, object?>
            {
                ["data_path"] = VolumesFolderName,
                ["nplanes"] = run.Config.NumPlanes,
                ["nchannels"] = 1,
                ["fs"] = volumeRate,
                ["Ly"] = run.Roi.Height,
                ["Lx"] = run.Roi.Width,
            };
            metadata["counts"] = new Dictionary<string, object?>
            {
                ["volumes_saved"] = run.Recorder.VolumesSaved,
                ["pages_written"] = run.Writer.PagesWritten,
                ["files"] = run.Writer.NumFiles,
                ["blank_pages"] = run.Writer.BlankPages,
                ["frames_lost_in_camera_buffer"] = run.Writer.LostFrames,
                ["frames_dropped_disk_too_slow"] = run.Writer.DroppedFrames,
                ["camera_missed_triggers_estimate"] = run.MissedTriggers,
                ["frames_skipped"] = run.Recorder.OutOfOrderFrames,
                ["frames_repeated_ignored"] = run.Recorder.RepeatedFrames,
                ["readback_samples"] = run.Readback.NumWritten,
                ["readback_missing_samples"] = run.Readback.MissingSamples,
                ["write_error"] = run.Writer.Error?.Message,
            };
            metadata["settings"] = SettingsSnapshot();
            return metadata;
        }

        /// <summary>
        /// Writes experiment.json, replacing it through a temporary file so that a crash never leaves it half written
        /// </summary>
        private void WriteMetadata(Run run)
        {
            string path = Path.Combine(run.Folder, MetadataFileName);
            string temp = path + ".tmp";
            string json = JsonSerializer.Serialize(Metadata(run), new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }

        private void TryWriteMetadata(Run run)
        {
            try { WriteMetadata(run); }
            catch (Exception ex)
            {
                run.Outcome += $" (writing {MetadataFileName} failed: {ex.Message})";
            }
        }

        #endregion

        #region State

        private void InputsChanged()
        {
            RaisePropertyChanged(nameof(SetupProblem));
            RaisePropertyChanged(nameof(CanStart));
            RaisePropertyChanged(nameof(VolumesToSave));
            RaisePropertyChanged(nameof(ExpectedDataGB));
            UpdateState();
        }

        private void ScanChanged()
        {
            RaisePropertyChanged(nameof(Config));
            RaisePropertyChanged(nameof(HasValidConfig));
            RaisePropertyChanged(nameof(VolumeRateHz));
            RaisePropertyChanged(nameof(NumPlanes));
            RaisePropertyChanged(nameof(MaxDisplayPlane));
            RaisePropertyChanged(nameof(ImageRoi));
            RaisePropertyChanged(nameof(DataRateMBps));
            RaisePropertyChanged(nameof(BufferSeconds));
            RaisePropertyChanged(nameof(FreeDiskGB));
            DisplayPlane = _displayPlane;
            InputsChanged();
        }

        private void RaiseRunChanged()
        {
            RaisePropertyChanged(nameof(IsRecording));
            RaisePropertyChanged(nameof(IsIdle));
            RaisePropertyChanged(nameof(CanStart));
            RaisePropertyChanged(nameof(LocksNavigation));
            RaiseProgressChanged();
            UpdateState();
        }

        private void RaiseProgressChanged()
        {
            RaisePropertyChanged(nameof(Progress));
            RaisePropertyChanged(nameof(ProgressText));
            RaisePropertyChanged(nameof(Backlog));
            RaisePropertyChanged(nameof(BacklogFraction));
            RaisePropertyChanged(nameof(BlankPages));
            RaisePropertyChanged(nameof(MissedTriggers));
        }

        private void UpdateState()
        {
            if (_run != null)
            {
                State = StepState.Open;
                StateHint = "Recording";
            }
            else if (!HasValidConfig)
            {
                State = Config != null ? StepState.NeedsAttention : StepState.Open;
                StateHint = Config != null ? "The accepted volume scan (step 4) is out of date" : "Needs an accepted volume scan (step 4)";
            }
            else
            {
                State = StepState.Open;
                StateHint = SetupProblem == "" ? "Ready to start" : SetupProblem;
            }
        }

        private void VolumeScan_ConfigAccepted(object? sender, EventArgs e)
        {
            ScanChanged();
        }

        private void VolumeScan_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(StepViewModel.State) || e.PropertyName == nameof(VolumeScanViewModel.AcceptedConfig))
                ScanChanged();
        }

        protected override void OnActivated()
        {
            // The shell stops the microscope when this step is selected; the live image appears once an experiment starts
            ScanChanged();
            if (_run == null && string.IsNullOrEmpty(StatusMessage))
                StatusMessage = "Enter the experiment details and press Start. The live image appears once the experiment runs.";
            else if (_run == null && SetupProblem != "")
                StatusMessage = SetupProblem;
        }

        protected override void OnDeactivated()
        {
            // The shell does not let the user leave this step while an experiment runs
        }

        #endregion

        #region IDisposable

        override protected void Dispose(bool disposing)
        {
            if (!IsDisposed && disposing)
            {
                _pollTimer.Stop();
                // The application closes during an experiment: save what was recorded
                var run = _run;
                if (run != null && !_isFinishing)
                {
                    StopScan(run, "stopped: the application was closed");
                    CloseWriters(run);
                    TryWriteMetadata(run);
                    _run = null;
                }
                _volumeScan.ConfigAccepted -= VolumeScan_ConfigAccepted;
                _volumeScan.PropertyChanged -= VolumeScan_PropertyChanged;
            }
            base.Dispose(disposing);
        }

        #endregion
    }
}
