using MatjesUtils;
using System;
using System.Threading;

namespace MatjesImager.Hardware
{
    /// <summary>
    /// Frame sink of an experiment: passes the kept planes of each volume to a VolumeStackWriter until the requested number
    /// of volumes is saved, and ignores the flyback frames in between. Lost frames on kept planes become blank pages so that the
    /// plane order in the files holds. Progress is polled, nothing is raised on the camera thread
    /// </summary>
    public sealed class ExperimentRecorder : IFrameSink
    {
        private readonly VolumeStackWriter _writer;

        private readonly int _framesPerVolume;

        private readonly int _firstPlane;

        private readonly int _lastPlane;

        private readonly long _volumesToSave;

        private long _volumesSaved = 0;

        private long _lastFrameNumber = -1;

        private long _outOfOrderFrames = 0;

        private long _repeatedFrames = 0;

        /// <param name="writer">Receives the kept planes</param>
        /// <param name="config">The accepted volume scan with the planes to keep</param>
        /// <param name="volumesToSave">The number of volumes to save, after which further frames are ignored</param>
        public ExperimentRecorder(VolumeStackWriter writer, VolumeScanConfig config, long volumesToSave)
        {
            ArgumentNullException.ThrowIfNull(writer);
            ArgumentNullException.ThrowIfNull(config);
            ArgumentOutOfRangeException.ThrowIfLessThan(volumesToSave, 1);
            if (writer.PlanesPerVolume != config.NumPlanes)
                throw new ArgumentException("The writer has to take the kept planes of the volume scan.", nameof(writer));
            _writer = writer;
            _framesPerVolume = config.ScanParams.FramesPerVolume;
            _firstPlane = config.FirstPlane;
            _lastPlane = config.LastPlane;
            _volumesToSave = volumesToSave;
        }

        /// <summary>
        /// Volumes whose last kept plane was passed to the writer
        /// </summary>
        public long VolumesSaved => Interlocked.Read(ref _volumesSaved);

        /// <summary>
        /// The number of volumes that will be saved
        /// </summary>
        public long VolumesToSave => _volumesToSave;

        /// <summary>
        /// Indicates that all requested volumes were passed to the writer
        /// </summary>
        public bool IsComplete => VolumesSaved >= _volumesToSave;

        /// <summary>
        /// Frame numbers that were skipped. Kept planes among them are saved as blank pages, so the plane order holds. Should stay 0
        /// </summary>
        public long OutOfOrderFrames => Interlocked.Read(ref _outOfOrderFrames);

        /// <summary>
        /// Frames handed over again, or out of order, which are ignored. Should stay 0
        /// </summary>
        public long RepeatedFrames => Interlocked.Read(ref _repeatedFrames);

        public void OnFrame(long frameNumber, IntPtr pixels, int width, int height, int rowBytes, double timestampSec)
        {
            if (!InOrder(frameNumber))
                return;
            if (!Accept(frameNumber, out long volume, out int plane))
                return;
            if (width != _writer.Width || height != _writer.Height)
            {
                // Cannot happen with a fixed ROI; keep the page count right regardless
                _writer.AddLostFrame(frameNumber, volume, plane - _firstPlane);
            }
            else
                _writer.AddFrame(pixels, rowBytes, frameNumber, volume, plane - _firstPlane, timestampSec);
            VolumeDone(plane);
        }

        public void OnFrameLost(long frameNumber)
        {
            if (!InOrder(frameNumber))
                return;
            if (!Accept(frameNumber, out long volume, out int plane))
                return;
            _writer.AddLostFrame(frameNumber, volume, plane - _firstPlane);
            VolumeDone(plane);
        }

        /// <summary>
        /// Ignores frames that were already handed over, and fills skipped kept planes with blank pages, so that every page
        /// in the files stays at its plane
        /// </summary>
        /// <returns>False if the frame is to be ignored</returns>
        private bool InOrder(long frameNumber)
        {
            if (frameNumber < 0)
                return false;
            if (frameNumber <= _lastFrameNumber)
            {
                Interlocked.Increment(ref _repeatedFrames);
                return false;
            }
            for (long missing = _lastFrameNumber + 1; missing < frameNumber; missing++)
            {
                Interlocked.Increment(ref _outOfOrderFrames);
                if (Accept(missing, out long volume, out int plane))
                {
                    _writer.AddLostFrame(missing, volume, plane - _firstPlane);
                    VolumeDone(plane);
                }
            }
            _lastFrameNumber = frameNumber;
            return true;
        }

        /// <summary>
        /// Decides whether a frame is a kept plane of a volume that still has to be saved
        /// </summary>
        private bool Accept(long frameNumber, out long volume, out int plane)
        {
            volume = 0;
            plane = 0;
            if (frameNumber < 0)
                return false;
            volume = frameNumber / _framesPerVolume;
            plane = (int)(frameNumber % _framesPerVolume);
            if (volume >= _volumesToSave)
                return false;
            return plane >= _firstPlane && plane <= _lastPlane;
        }

        private void VolumeDone(int plane)
        {
            if (plane == _lastPlane)
                Interlocked.Increment(ref _volumesSaved);
        }
    }
}
