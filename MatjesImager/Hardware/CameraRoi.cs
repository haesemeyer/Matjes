using System;

namespace MatjesImager.Hardware
{
    /// <summary>
    /// A camera region of interest (DCAM subarray) in sensor pixels. X and Width are columns, Y and Height are rows.
    /// The Fusion reads out row by row, so only Height determines how fast frames can be read out
    /// </summary>
    public readonly record struct CameraRoi(int X, int Y, int Width, int Height)
    {
        /// <summary>
        /// The whole sensor
        /// </summary>
        public static CameraRoi FullSensor => new(0, 0, FusionTiming.SensorWidth, FusionTiming.SensorHeight);

        /// <summary>
        /// The ROI the camera used before the ROI could be set: all columns, 2048 rows
        /// </summary>
        public static CameraRoi Default => new(0, 160, FusionTiming.SensorWidth, 2048);

        /// <summary>
        /// The column right of the ROI
        /// </summary>
        public int Right => X + Width;

        /// <summary>
        /// The row below the ROI
        /// </summary>
        public int Bottom => Y + Height;

        /// <summary>
        /// Indicates whether the ROI lies on the sensor and on the camera's subarray grid
        /// </summary>
        public bool IsValid => this == Snapped(this, minSize: FusionTiming.SubarrayStep);

        /// <summary>
        /// Returns the nearest ROI the camera accepts: positions and sizes on multiples of the subarray step,
        /// at least minSize pixels wide and high and entirely on the sensor
        /// </summary>
        /// <param name="roi">The requested ROI</param>
        /// <param name="minSize">The smallest width and height, rounded up to the subarray step</param>
        public static CameraRoi Snapped(CameraRoi roi, int minSize = FusionTiming.SubarrayStep)
        {
            int step = FusionTiming.SubarrayStep;
            minSize = Math.Max(step, (minSize + step - 1) / step * step);
            int width = SnapSize(roi.Width, minSize, FusionTiming.SensorWidth);
            int height = SnapSize(roi.Height, minSize, FusionTiming.SensorHeight);
            int x = SnapPosition(roi.X, width, FusionTiming.SensorWidth);
            int y = SnapPosition(roi.Y, height, FusionTiming.SensorHeight);
            return new CameraRoi(x, y, width, height);
        }

        /// <summary>
        /// The ROI spanned by two corners (in any order), snapped to what the camera accepts
        /// </summary>
        public static CameraRoi FromCorners(double x1, double y1, double x2, double y2, int minSize = FusionTiming.SubarrayStep)
        {
            int left = (int)Math.Floor(Math.Min(x1, x2));
            int top = (int)Math.Floor(Math.Min(y1, y2));
            int right = (int)Math.Ceiling(Math.Max(x1, x2));
            int bottom = (int)Math.Ceiling(Math.Max(y1, y2));
            return Snapped(new CameraRoi(left, top, right - left, bottom - top), minSize);
        }

        /// <summary>
        /// The same size, centered on the sensor in the given directions
        /// </summary>
        public CameraRoi Centered(bool horizontally, bool vertically)
        {
            int x = horizontally ? (FusionTiming.SensorWidth - Width) / 2 : X;
            int y = vertically ? (FusionTiming.SensorHeight - Height) / 2 : Y;
            return Snapped(this with { X = x, Y = y });
        }

        public override string ToString() => $"{Width} x {Height} at ({X}, {Y})";

        private static int SnapSize(int size, int minSize, int sensorSize)
        {
            int step = FusionTiming.SubarrayStep;
            size = (int)Math.Round(size / (double)step) * step;
            return Math.Clamp(size, minSize, sensorSize);
        }

        private static int SnapPosition(int position, int size, int sensorSize)
        {
            int step = FusionTiming.SubarrayStep;
            position = (int)Math.Round(position / (double)step) * step;
            return Math.Clamp(position, 0, sensorSize - size);
        }
    }

    /// <summary>
    /// Readout timing of the Hamamatsu ORCA-Fusion (C14440-20UP) in fast scan mode, as used by CameraStream,
    /// from the instruction manual: the sensor is read out row by row with a fixed line interval (1H), and in
    /// synchronous readout trigger mode the shortest trigger interval is (rows + 5) * 1H. For a 2048-row ROI that
    /// is 9.99 ms (100 Hz) and for the full sensor 11.24 ms (88.9 Hz). Columns do not matter for the camera itself
    /// </summary>
    public static class FusionTiming
    {
        /// <summary>
        /// Sensor columns
        /// </summary>
        public const int SensorWidth = 2304;

        /// <summary>
        /// Sensor rows
        /// </summary>
        public const int SensorHeight = 2304;

        /// <summary>
        /// Subarray positions and sizes are multiples of this (normal area mode through DCAM)
        /// </summary>
        public const int SubarrayStep = 4;

        /// <summary>
        /// Readout time of one row (1H) in fast scan mode, in seconds
        /// </summary>
        public const double FastScanLineIntervalSeconds = 4.867647e-6;

        /// <summary>
        /// Rows' worth of extra time between triggers in synchronous readout mode
        /// </summary>
        public const int SyncReadoutExtraLines = 5;

        /// <summary>
        /// The shortest trigger interval in synchronous readout mode for the given number of rows, in seconds
        /// </summary>
        /// <param name="rows">The ROI height</param>
        /// <param name="lineIntervalSeconds">The line interval (1H), fast scan by default</param>
        public static double MinTriggerIntervalSeconds(int rows, double lineIntervalSeconds = FastScanLineIntervalSeconds)
        {
            return (rows + SyncReadoutExtraLines) * lineIntervalSeconds;
        }

        /// <summary>
        /// The highest frame rate in synchronous readout mode for the given number of rows, in Hz
        /// </summary>
        /// <param name="rows">The ROI height</param>
        /// <param name="lineIntervalSeconds">The line interval (1H), fast scan by default</param>
        public static double MaxFrameRateHz(int rows, double lineIntervalSeconds = FastScanLineIntervalSeconds)
        {
            return 1.0 / MinTriggerIntervalSeconds(rows, lineIntervalSeconds);
        }
    }

    /// <summary>
    /// Readout timing the camera reported (through DCAM) after it was set up with an ROI. Entries the camera did not report are null
    /// </summary>
    /// <param name="Roi">The ROI the camera actually applied</param>
    /// <param name="ReadoutTimeSeconds">Time to read out one frame</param>
    /// <param name="MinTriggerIntervalSeconds">Shortest allowed interval between triggers</param>
    /// <param name="LineIntervalSeconds">Readout time of one row (1H)</param>
    public sealed record CameraTiming(CameraRoi Roi, double? ReadoutTimeSeconds, double? MinTriggerIntervalSeconds, double? LineIntervalSeconds)
    {
        /// <summary>
        /// The highest frame rate: from the reported minimum trigger interval if there is one, otherwise calculated
        /// from the reported (or nominal) line interval
        /// </summary>
        public double MaxFrameRateHz
        {
            get
            {
                if (MinTriggerIntervalSeconds is double interval && interval > 0)
                    return 1.0 / interval;
                return FusionTiming.MaxFrameRateHz(Roi.Height, LineIntervalSeconds is double line && line > 0 ? line : FusionTiming.FastScanLineIntervalSeconds);
            }
        }

        /// <summary>
        /// Indicates whether the camera reported its minimum trigger interval, so MaxFrameRateHz is the camera's own figure
        /// </summary>
        public bool IsReportedByCamera => MinTriggerIntervalSeconds is double interval && interval > 0;
    }
}
