using Hamamatsu.Dcam;
using Hamamatsu.Native;
using MatjesUtils;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace MatjesImager.Hardware
{
    /// <summary>
    /// Encapsulates hardware triggered acquisition from the Fusion camera, conversion of the 16-bit
    /// camera frames to 8-bit display images and writing them to a display source.
    /// NOTE: The camera waits on the counter of ScanControl for triggering, so Start has to be called before
    /// starting a scan on the ScanControl object
    /// </summary>
    public unsafe class CameraStream : PropertyChangeNotification, IDisposable
    {
        #region Members

        private DcamCamera? _camera;

        private EZImageSource? _display;

        private Image8? _camImage;

        private Image16? _camImage16;

        /// <summary>
        /// Guards _camImage so that the latest frame can be copied from the UI thread while frames arrive
        /// NOTE: Never hold this lock while writing to the display since that blocks on the UI thread
        /// </summary>
        private readonly object _frameLock = new object();

        private bool _isAcquiring = false;

        private CancellationTokenSource? _cancellationTokenSource;

        private System.Threading.Tasks.Task? _acquisitionTask;

        private bool disposedValue;

        private int _frameIndex = 0;

        private double _frameRate = 0;

        private double _image_scale_min = 0.0;

        private double _image_scale_max = ushort.MaxValue;

        private int _framesPerVolume = 0;

        private double _nominalFrameRate = 0;

        private int _displayEveryVolumes = 1;

        private int _displayPlane = 0;

        private int _missedFrames = 0;

        private long _skippedFrames = 0;

        private CameraRoi _roi;

        private CameraTiming? _timing;

        private IFrameSink? _frameSink;

        private int _bufferFrames = DefaultBufferFrames;

        private long _lostFrames = 0;

        #endregion

        #region Constants

        /// <summary>
        /// The camera frame number of the frame exposed while z sample 0 was generated. With synchronous readout
        /// the first trigger edge starts the first exposure and the next edge reads it out, so camera frame n is
        /// exposed during z samples [n * SamplesPerFrame, (n + 1) * SamplesPerFrame). Change this if the rig shows an offset
        /// </summary>
        public const int FirstFrameNumber = 0;

        /// <summary>
        /// Frames in the camera's ring buffer unless BufferFrames is set
        /// </summary>
        public const int DefaultBufferFrames = 10;

        /// <summary>
        /// Frames this close to being overwritten in the camera's ring buffer count as lost rather than being handed to the
        /// frame sink, since the camera could overwrite them while they are copied
        /// </summary>
        private const int _overwriteMarginFrames = 3;

        #endregion

        /// <summary>
        /// Creates a new camera stream
        /// </summary>
        /// <param name="roi">The region of the sensor to read out</param>
        /// <param name="displayEvery">Every displayEvery-th frame will be written to the display</param>
        public CameraStream(CameraRoi roi, int displayEvery = 10)
        {
            _roi = CameraRoi.Snapped(roi);
            DisplayEvery = displayEvery;
            _display = new EZImageSource_LH();
        }

        #region Properties

        /// <summary>
        /// The region of the sensor that is read out. Before Start this is the requested ROI,
        /// afterwards the ROI the camera applied. Frame pixel (0, 0) is sensor pixel (Roi.X, Roi.Y)
        /// </summary>
        public CameraRoi Roi
        {
            get { return _roi; }
            private set { _roi = value; RaisePropertyChanged(nameof(Roi)); }
        }

        /// <summary>
        /// The readout timing the camera reported for the ROI once it was armed, null before
        /// </summary>
        public CameraTiming? Timing
        {
            get { return _timing; }
            private set { _timing = value; RaisePropertyChanged(nameof(Timing)); }
        }

        /// <summary>
        /// The display source for the live camera stream
        /// </summary>
        public EZImageSource? Display => _display;

        /// <summary>
        /// Every DisplayEvery-th frame will be written to the display
        /// </summary>
        public int DisplayEvery { get; set; }

        /// <summary>
        /// The number of frames received since acquisition start
        /// </summary>
        public int FrameIndex
        {
            get { return _frameIndex; }
            private set { _frameIndex = value; RaisePropertyChanged(nameof(FrameIndex)); }
        }

        /// <summary>
        /// The average frame rate since acquisition start based on camera timestamps
        /// </summary>
        public double FrameRate
        {
            get { return _frameRate; }
            private set { _frameRate = value; RaisePropertyChanged(nameof(FrameRate)); }
        }

        /// <summary>
        /// 16-bit value that will be mapped to 0 in the 8-bit image
        /// </summary>
        public double ImageScaleMin
        {
            get { return _image_scale_min; }
            set { _image_scale_min = value; RaisePropertyChanged(nameof(ImageScaleMin)); }
        }

        /// <summary>
        /// 16-bit value that will be mapped to 255 in the 8-bit image
        /// </summary>
        public double ImageScaleMax
        {
            get { return _image_scale_max; }
            set { _image_scale_max = value; RaisePropertyChanged(nameof(ImageScaleMax)); }
        }

        /// <summary>
        /// Indicates whether acquisition is running
        /// </summary>
        public bool IsAcquiring => _isAcquiring;

        /// <summary>
        /// The number of frames per volume during a volume scan, 0 otherwise. Frame n is plane n % FramesPerVolume of
        /// volume n / FramesPerVolume, which holds as long as the camera does not miss a trigger (see MissedFrames)
        /// </summary>
        public int FramesPerVolume => _framesPerVolume;

        /// <summary>
        /// During a volume scan only this plane is shown on the display, since every n-th frame would cycle through depths
        /// </summary>
        public int DisplayPlane
        {
            get { return _displayPlane; }
            set
            {
                _displayPlane = _framesPerVolume > 0 ? Math.Clamp(value, 0, _framesPerVolume - 1) : 0;
                RaisePropertyChanged(nameof(DisplayPlane));
            }
        }

        /// <summary>
        /// Triggers the camera did not answer with a frame, estimated from the frame timestamps. Only counted when the
        /// nominal frame rate is known (set for all scans the microscope starts). During volume scans any missed frame shifts the plane assignment of all later frames
        /// </summary>
        public int MissedFrames
        {
            get { return _missedFrames; }
            private set { _missedFrames = value; RaisePropertyChanged(nameof(MissedFrames)); }
        }

        /// <summary>
        /// Receives every frame in order, also those the display skips (see IFrameSink). Set before Start, null for none
        /// </summary>
        public IFrameSink? FrameSink
        {
            get { return _frameSink; }
            set
            {
                if (_isAcquiring)
                    throw new InvalidOperationException("Cannot change the frame sink while camera acquisition is running");
                _frameSink = value;
            }
        }

        /// <summary>
        /// The number of frames in the camera's ring buffer. A frame sink only gets frames that are still in the buffer when it
        /// catches up, so larger buffers absorb longer stalls. Set before Start
        /// </summary>
        public int BufferFrames
        {
            get { return _bufferFrames; }
            set
            {
                if (_isAcquiring)
                    throw new InvalidOperationException("Cannot change the camera buffer while camera acquisition is running");
                ArgumentOutOfRangeException.ThrowIfLessThan(value, _overwriteMarginFrames + 2);
                _bufferFrames = value;
            }
        }

        /// <summary>
        /// Frames that were overwritten in the camera buffer before they could be handed to the frame sink. Always 0 without a sink
        /// </summary>
        public long LostFrames
        {
            get { return Interlocked.Read(ref _lostFrames); }
        }

        /// <summary>
        /// Frames the camera delivered but that were not processed for display because processing fell behind.
        /// These do not affect the plane assignment, and a frame sink still receives them (see LostFrames)
        /// </summary>
        public long SkippedFrames
        {
            get { return _skippedFrames; }
            private set { _skippedFrames = value; RaisePropertyChanged(nameof(SkippedFrames)); }
        }

        #endregion

        #region Methods

        /// <summary>
        /// Prepares the stream for a volume scan: frames are tagged with their plane and only DisplayPlane is shown.
        /// Has to be called before Start
        /// </summary>
        /// <param name="framesPerVolume">The number of frames per volume</param>
        /// <param name="frameRateHz">The nominal camera frame rate, used to detect missed frames</param>
        /// <param name="displayRateHz">The display shows the selected plane of at most about this many volumes per second</param>
        public void ConfigureVolumeScan(int framesPerVolume, double frameRateHz, double displayRateHz = 10)
        {
            if (_isAcquiring)
                throw new InvalidOperationException("Cannot configure a volume scan while camera acquisition is running");
            ArgumentOutOfRangeException.ThrowIfLessThan(framesPerVolume, 1);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRateHz);
            _framesPerVolume = framesPerVolume;
            _nominalFrameRate = frameRateHz;
            double volumeRate = frameRateHz / framesPerVolume;
            _displayEveryVolumes = Math.Max(1, (int)Math.Round(volumeRate / displayRateHz));
            DisplayPlane = _displayPlane;
            RaisePropertyChanged(nameof(FramesPerVolume));
        }

        /// <summary>
        /// Sets the trigger rate the camera should follow so that missed triggers are counted (see MissedFrames).
        /// ConfigureVolumeScan sets it for volume scans. Has to be called before Start
        /// </summary>
        /// <param name="frameRateHz">The nominal camera frame rate</param>
        public void SetNominalFrameRate(double frameRateHz)
        {
            if (_isAcquiring)
                throw new InvalidOperationException("Cannot change the nominal frame rate while camera acquisition is running");
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRateHz);
            _nominalFrameRate = frameRateHz;
        }

        /// <summary>
        /// Opens and arms the camera for hardware triggered acquisition and starts the receiving thread
        /// </summary>
        public void Start()
        {
            if (_isAcquiring)
                throw new InvalidOperationException("Invoked Start while camera acquisition is running");
            try
            {
                _camera = new DcamCamera(0);
                _camera.SetPixelType(DcamNative.DCAM_PIXELTYPE.DCAM_PIXELTYPE_MONO16);
                _camera.SetReadoutSpeed(DcamNative.DCAM_READOUT_SPEED.DCAMPROP_READOUT_SPEED_FAST);
                _camera.SetROI(xOffset: _roi.X, yOffset: _roi.Y, width: _roi.Width, height: _roi.Height);
                _camera.ConfigureHardwareTrigger();
                ReadAppliedRoiAndTiming();
                _camera.AllocateBuffer(_bufferFrames);
                _camera.StartCapture(DcamNative.DCAMCAP_START.SEQUENCE);
                _isAcquiring = true;
                _cancellationTokenSource?.Dispose();
                _cancellationTokenSource = new CancellationTokenSource();
                var token = _cancellationTokenSource.Token;
                _acquisitionTask = System.Threading.Tasks.Task.Run(() => AcquisitionLoop(token));
            }
            catch (Exception)
            {
                _isAcquiring = false;
                _camera?.Dispose();
                _camera = null;
                throw;
            }
        }

        /// <summary>
        /// Reads back the subarray the camera applied (it may round) and the readout timing it reports for it
        /// </summary>
        private void ReadAppliedRoiAndTiming()
        {
            int Read(int propId, int fallback)
            {
                double? value = _camera!.TryGetProperty(propId);
                return value.HasValue ? (int)Math.Round(value.Value) : fallback;
            }
            Roi = new CameraRoi(Read(DcamNative.DCAM_IDPROP_SUBARRAYHPOS, _roi.X), Read(DcamNative.DCAM_IDPROP_SUBARRAYVPOS, _roi.Y),
                Read(DcamNative.DCAM_IDPROP_SUBARRAYHSIZE, _roi.Width), Read(DcamNative.DCAM_IDPROP_SUBARRAYVSIZE, _roi.Height));
            _camera!.GetReadoutTiming(out double? readoutTime, out double? minTriggerInterval, out double? lineInterval);
            Timing = new CameraTiming(Roi, readoutTime, minTriggerInterval, lineInterval);
        }

        /// <summary>
        /// Stops acquisition, waits for the receiving thread to finish and closes the camera
        /// </summary>
        public void Stop()
        {
            if (!_isAcquiring)
                return;
            _isAcquiring = false;
            _cancellationTokenSource?.Cancel();
            // Wait for the receiving thread to leave the camera alone before closing it. The thread
            // waits at most 2 s for a frame, so this returns at the latest after the frame timeout
            try { _acquisitionTask?.Wait(5000); }
            catch (AggregateException) { }
            _acquisitionTask = null;
            if (_camera != null)
            {
                _camera.StopCapture();
                _camera.ReleaseBuffer();
                _camera.Dispose();
                _camera = null;
            }
        }

        /// <summary>
        /// Returns a copy of the most recent 8-bit frame or null if no frame has been received yet.
        /// The caller owns (and has to dispose) the returned image
        /// </summary>
        public Image8? CopyLatestFrame()
        {
            lock (_frameLock)
            {
                if (_camImage == null || FrameIndex == 0)
                    return null;
                var copy = new Image8(_camImage.Size);
                ipp.ip.ippiCopy_8u_C1R(_camImage.Image, _camImage.Stride, copy.Image, copy.Stride, _camImage.Size);
                return copy;
            }
        }

        /// <summary>
        /// Returns a copy of the most recent 16-bit camera frame or null if no frame has been received yet.
        /// The caller owns (and has to dispose) the returned image
        /// </summary>
        public Image16? CopyLatestRawFrame()
        {
            lock (_frameLock)
            {
                if (_camImage16 == null || FrameIndex == 0)
                    return null;
                var copy = new Image16(_camImage16.Width, _camImage16.Height);
                ipp.ip.ippiCopy_16u_C1R(_camImage16.Image, _camImage16.Stride, copy.Image, copy.Stride, _camImage16.Size);
                return copy;
            }
        }

        private void AcquisitionLoop(CancellationToken token)
        {
            FrameIndex = 0;
            FrameRate = 0;
            MissedFrames = 0;
            SkippedFrames = 0;
            Interlocked.Exchange(ref _lostFrames, 0);
            RaisePropertyChanged(nameof(LostFrames));
            var sink = _frameSink;
            // The camera frame count (from 0) of the next frame to hand to the sink
            long nextForSink = 0;
            double all_deltas = 0;
            double current;
            double last = -1;
            int lastFrameCount = 0;
            while (_isAcquiring && !token.IsCancellationRequested)
            {
                if (_camera!.WaitForFrame(2000))
                {
                    // frameCount is the number of frames captured since the start, also those we did not get to process
                    _camera.GetTransferInfo(out int frameCount, out int newestFrameIndex);
                    // The wait can also return for a frame that was already handed over while catching up, so only frames
                    // from nextForSink on are new. The newest is handed over below
                    bool newestIsNew = frameCount - 1 >= nextForSink;
                    if (sink != null)
                    {
                        // Hand over every frame that arrived since the last one, oldest first
                        for (long n = nextForSink; n < frameCount - 1; n++)
                            HandOlderFrameToSink(sink, n, frameCount);
                    }
                    DcamNative.DCAMBUF_FRAME frame = _camera.LockFrame(newestFrameIndex);
                    if (sink != null && newestIsNew)
                        sink.OnFrame(frameCount - 1 - FirstFrameNumber, frame.buf, frame.width, frame.height, frame.rowbytes, Timestamp(frame));
                    nextForSink = Math.Max(nextForSink, frameCount);
                    ProcessFrame(frame.buf, frame.width, frame.height, frame.rowbytes, frameCount - 1 - FirstFrameNumber, token);
                    current = Timestamp(frame);
                    if (last > 0)
                    {
                        all_deltas += current - last;
                        FrameRate = (double)FrameIndex / all_deltas;
                        if (_nominalFrameRate > 0)
                        {
                            // More time passed than the frames that arrived account for: the camera missed triggers
                            double expectedFrames = (current - last) * _nominalFrameRate;
                            int arrivedFrames = frameCount - lastFrameCount;
                            if (expectedFrames > arrivedFrames + 0.5)
                                MissedFrames += (int)Math.Round(expectedFrames - arrivedFrames);
                        }
                    }
                    if (frameCount - FrameIndex != SkippedFrames)
                        SkippedFrames = frameCount - FrameIndex;
                    last = current;
                    lastFrameCount = frameCount;
                }
                else
                {
                    Console.WriteLine("Timeout waiting for frame.");
                }
            }
        }

        private static double Timestamp(DcamNative.DCAMBUF_FRAME frame)
        {
            return frame.timestamp_sec + (double)frame.timestamp_microsec / 1000000.0;
        }

        /// <summary>
        /// Hands a frame that is not the newest to the frame sink, or reports it lost if the camera may have overwritten it
        /// </summary>
        /// <param name="n">The frame's camera frame count, from 0</param>
        /// <param name="frameCount">The number of frames the camera has captured</param>
        private void HandOlderFrameToSink(IFrameSink sink, long n, int frameCount)
        {
            long frameNumber = n - FirstFrameNumber;
            // Frame n sits in buffer slot n % BufferFrames until frame n + BufferFrames arrives
            if (frameCount - 1 - n >= _bufferFrames - _overwriteMarginFrames)
            {
                Interlocked.Increment(ref _lostFrames);
                RaisePropertyChanged(nameof(LostFrames));
                sink.OnFrameLost(frameNumber);
                return;
            }
            DcamNative.DCAMBUF_FRAME frame = _camera!.LockFrame((int)(n % _bufferFrames));
            sink.OnFrame(frameNumber, frame.buf, frame.width, frame.height, frame.rowbytes, Timestamp(frame));
        }

        /// <param name="frameNumber">The number of the frame since the start of the scan, which determines its plane during volume scans</param>
        private void ProcessFrame(IntPtr unmanagedBuffer, int width, int height, int rowBytes, long frameNumber, CancellationToken token)
        {
            lock (_frameLock)
            {
                if (_camImage == null || _camImage.Width != width || _camImage.Height != height)
                {
                    _camImage?.Dispose();
                    _camImage16?.Dispose();
                    _camImage = new Image8(new ipp.IppiSize(width, height));
                    _camImage16 = new Image16(width, height);
                }
                ipp.ip.ippiCopy_16u_C1R((ushort*)unmanagedBuffer, rowBytes, _camImage16!.Image, _camImage16.Stride, _camImage16.Size);
                double scale_factor = (double)byte.MaxValue / (ImageScaleMax - ImageScaleMin);
                double min_value = -ImageScaleMin * scale_factor;
                ipp.ip.ippiScaleC_16u8u_C1R(_camImage16.Image, _camImage16.Stride, scale_factor, min_value, _camImage.Image, _camImage.Stride, _camImage16.Size, ipp.IppHintAlgorithm.ippAlgHintFast);
            }
            // During volume scans only the selected plane is shown, otherwise every DisplayEvery-th frame
            bool display;
            if (_framesPerVolume > 0)
                display = frameNumber >= 0 && frameNumber % _framesPerVolume == _displayPlane && (frameNumber / _framesPerVolume) % _displayEveryVolumes == 0;
            else
                display = FrameIndex % DisplayEvery == 0;
            // Writing to the display only reads _camImage on this thread, which is also the only writer
            if (display && _display != null)
            {
                try
                {
                    _display.Write(_camImage!, token.WaitHandle);
                }
                catch (OperationCanceledException) { }
            }
            FrameIndex++;
        }

        #endregion

        #region IDisposable

        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    Stop();
                    _cancellationTokenSource?.Dispose();
                    _display?.Dispose();
                    lock (_frameLock)
                    {
                        _camImage?.Dispose();
                        _camImage16?.Dispose();
                    }
                }
                disposedValue = true;
            }
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        #endregion
    }
}
