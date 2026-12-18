using MatjesImager.Hardware;
using MatjesUtils;
using System;
using System.Collections.Generic;
using System.Text;

namespace MatjesImager.ViewModels
{
    /// <summary>
    /// The first workflow step: live preview with fixed, user-set piezo and sheet positions to find the sample
    /// and bring both sheets into focus. Positions are set with the shell's shared position controls.
    /// The step owns the preview settings (frame rate) that all steps running in preview share, so the shell
    /// starts preview through this step
    /// </summary>
    public class PreviewViewModel : StepViewModel
    {
        #region Constants

        /// <summary>
        /// The lowest preview frame rate that can be set
        /// </summary>
        public const int MinFrameRateHz = 1;

        /// <summary>
        /// The rate at which frames are written to the display. Faster frame rates only show every n-th frame
        /// </summary>
        public const int DisplayRateHz = 10;

        /// <summary>
        /// The percentile of pixel values mapped to black by auto contrast
        /// </summary>
        private const double _autoContrastLowPercentile = 0.5;

        /// <summary>
        /// The percentile of pixel values mapped to white by auto contrast
        /// </summary>
        private const double _autoContrastHighPercentile = 99.9;

        /// <summary>
        /// Smallest display range set by auto contrast (the minimum range of the shell's display slider)
        /// </summary>
        private const double _minDisplayRange = 10;

        private const string _openHint = "Mark the sample as found once both sheets are in focus";

        #endregion

        #region Members

        private Microscope lightSheet => App.LightSheet;

        private int _frameRateHz = 100;

        private int _requestedFrameRateHz = 100;

        private string _statusMessage = "";

        /// <summary>
        /// Display scaling carried over to the new camera stream when preview restarts
        /// </summary>
        private double _imageScaleMin = 0;

        private double _imageScaleMax = ushort.MaxValue;

        #endregion

        public PreviewViewModel() : base(1, "Find sample", MicroscopeMode.Preview)
        {
            StatusMessage = "Use the position controls to find the sample and bring both sheets into focus.";
            StateHint = _openHint;
            lightSheet.PropertyChanged += LightSheet_PropertyChanged;
        }

        /// <summary>
        /// Follows the highest frame rate, which changes with the sheet extents in the position controls
        /// </summary>
        private void LightSheet_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(Microscope.MaxFrameRateHz))
                return;
            RaisePropertyChanged(nameof(MaxFrameRateHz));
            if (RequestedFrameRateHz > MaxFrameRateHz)
                RequestedFrameRateHz = MaxFrameRateHz;
        }

        #region Properties

        /// <summary>
        /// The camera frame rate of the running preview. The camera exposes for the whole frame period, so lower rates give brighter images
        /// </summary>
        public int FrameRateHz
        {
            get { return _frameRateHz; }
            private set
            {
                _frameRateHz = value;
                RaisePropertyChanged(nameof(FrameRateHz));
                RaisePropertyChanged(nameof(CanApplyFrameRate));
            }
        }

        /// <summary>
        /// The frame rate entered by the user, applied with ApplyFrameRate
        /// </summary>
        public int RequestedFrameRateHz
        {
            get { return _requestedFrameRateHz; }
            set
            {
                _requestedFrameRateHz = Math.Clamp(value, MinFrameRateHz, Math.Max(MinFrameRateHz, MaxFrameRateHz));
                RaisePropertyChanged(nameof(RequestedFrameRateHz));
                RaisePropertyChanged(nameof(RequestedExposureMs));
                RaisePropertyChanged(nameof(CanApplyFrameRate));
            }
        }

        /// <summary>
        /// The highest preview frame rate with the current camera ROI (step 2), scan hardware limit and sheet extents
        /// </summary>
        public int MaxFrameRateHz => lightSheet.MaxFrameRateHz;

        /// <summary>
        /// The exposure time resulting from the requested frame rate
        /// </summary>
        public double RequestedExposureMs => 1000.0 / RequestedFrameRateHz;

        /// <summary>
        /// Indicates whether the requested frame rate differs from the running one
        /// </summary>
        public bool CanApplyFrameRate => RequestedFrameRateHz != FrameRateHz;

        /// <summary>
        /// Indicates whether the user marked the sample as found, which marks the step as done
        /// </summary>
        public bool IsSampleFound
        {
            get { return State == StepState.Done; }
            set
            {
                State = value ? StepState.Done : StepState.Open;
                StateHint = value ? "Sample found" : _openHint;
                RaisePropertyChanged(nameof(IsSampleFound));
            }
        }

        /// <summary>
        /// Instructions and errors shown in the panel
        /// </summary>
        public string StatusMessage
        {
            get { return _statusMessage; }
            private set { _statusMessage = value; RaisePropertyChanged(nameof(StatusMessage)); }
        }

        #endregion

        #region Methods

        /// <summary>
        /// (Re)starts the preview at the current frame rate, keeping the display scaling of the previous camera stream.
        /// Used by the shell to enter preview, by this step to change the frame rate and by the ROI step.
        /// If the ROI or the sheet extents do not allow the frame rate, the preview runs at the highest rate they allow
        /// </summary>
        /// <param name="roi">The camera ROI for this preview only, or null for the stored ROI</param>
        /// <param name="frameRateHz">The frame rate for this preview only, or null for the preview frame rate</param>
        /// <returns>The frame rate the preview runs at</returns>
        internal int StartPreview(CameraRoi? roi = null, int? frameRateHz = null)
        {
            if (lightSheet.Camera != null)
            {
                _imageScaleMin = lightSheet.Camera.ImageScaleMin;
                _imageScaleMax = lightSheet.Camera.ImageScaleMax;
            }
            int rate = Math.Max(1, Math.Min(frameRateHz ?? FrameRateHz, lightSheet.MaxFrameRateWithSheetsFor(roi ?? lightSheet.Roi)));
            lightSheet.Stop();
            lightSheet.StartIdleScan(rate, roi: roi);
            var camera = lightSheet.Camera!;
            camera.DisplayEvery = Math.Max(1, rate / DisplayRateHz);
            camera.ImageScaleMin = _imageScaleMin;
            camera.ImageScaleMax = _imageScaleMax;
            return rate;
        }

        /// <summary>
        /// Restarts the preview at the requested frame rate
        /// </summary>
        public void ApplyFrameRate()
        {
            if (!CanApplyFrameRate)
                return;
            FrameRateHz = RequestedFrameRateHz;
            if (IsInDesignMode || !IsActive)
                return;
            try
            {
                int rate = StartPreview();
                if (rate != FrameRateHz)
                    FrameRateHz = rate;
                StatusMessage = $"Preview running at {rate} Hz ({1000.0 / rate:F1} ms exposure).";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not restart preview: {ex.Message}";
            }
        }

        /// <summary>
        /// Sets the display scaling from the pixel value distribution of the latest frame
        /// </summary>
        public void AutoContrast()
        {
            var camera = lightSheet.Camera;
            using var frame = camera?.CopyLatestRawFrame();
            if (camera == null || frame == null)
            {
                StatusMessage = "No frame received yet.";
                return;
            }
            var (low, high) = AutoContrastRange(frame);
            camera.ImageScaleMin = low;
            camera.ImageScaleMax = high;
        }

        /// <summary>
        /// The display range that maps the given percentiles of a frame's pixel values to black and white
        /// </summary>
        internal static unsafe (double low, double high) AutoContrastRange(Image16 frame)
        {
            var histogram = new long[ushort.MaxValue + 1];
            for (int y = 0; y < frame.Height; y++)
            {
                ushort* row = frame[0, y];
                for (int x = 0; x < frame.Width; x++)
                    histogram[row[x]]++;
            }
            long numPixels = (long)frame.Width * frame.Height;
            double low = Percentile(histogram, numPixels, _autoContrastLowPercentile);
            double high = Percentile(histogram, numPixels, _autoContrastHighPercentile);
            if (high - low < _minDisplayRange)
                high = Math.Min(low + _minDisplayRange, ushort.MaxValue);
            low = Math.Min(low, high - _minDisplayRange);
            return (low, high);
        }

        /// <summary>
        /// The smallest pixel value at or below which the given percentage of pixels lies
        /// </summary>
        private static int Percentile(long[] histogram, long numPixels, double percent)
        {
            long target = (long)Math.Ceiling(numPixels * percent / 100.0);
            long cumulative = 0;
            for (int value = 0; value < histogram.Length; value++)
            {
                cumulative += histogram[value];
                if (cumulative >= target)
                    return value;
            }
            return histogram.Length - 1;
        }

        protected override void OnActivated()
        {
            // The camera ROI may have changed in step 2
            RaisePropertyChanged(nameof(MaxFrameRateHz));
            if (RequestedFrameRateHz > MaxFrameRateHz)
                RequestedFrameRateHz = MaxFrameRateHz;
            if (FrameRateHz > MaxFrameRateHz)
            {
                FrameRateHz = MaxFrameRateHz;
                StatusMessage = $"The camera ROI and sheet extents allow at most {MaxFrameRateHz} Hz, so the preview frame rate was lowered to that.";
            }
        }

        #endregion
    }
}
