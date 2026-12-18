using System;

namespace MatjesImager.Hardware
{
    /// <summary>
    /// Receives every camera frame of a scan in order, e.g. to save it. Called on the camera's receiving thread,
    /// so implementations have to return quickly and must not wait on the UI thread
    /// </summary>
    public interface IFrameSink
    {
        /// <summary>
        /// A frame arrived. The pixels are only valid during the call
        /// </summary>
        /// <param name="frameNumber">The frame's number since the scan start (see CameraStream.FirstFrameNumber); during
        /// volume scans frame n is plane n % FramesPerVolume of volume n / FramesPerVolume. Negative before the first scan frame</param>
        /// <param name="pixels">The first pixel, unsigned 16-bit</param>
        /// <param name="width">Frame width in pixels</param>
        /// <param name="height">Frame height in pixels</param>
        /// <param name="rowBytes">Bytes from one row to the next</param>
        /// <param name="timestampSec">The camera's timestamp of the frame in seconds</param>
        void OnFrame(long frameNumber, IntPtr pixels, int width, int height, int rowBytes, double timestampSec);

        /// <summary>
        /// The camera delivered the frame but it was overwritten in the camera buffer before it could be handed over
        /// </summary>
        /// <param name="frameNumber">The frame's number since the scan start, as in OnFrame</param>
        void OnFrameLost(long frameNumber);
    }
}
