using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace MatjesUtils
{
    /// <summary>
    /// The widest safe sweep of the sheet-forming galvo mirrors for a camera frame rate. The galvos sweep SweepsPerFrame times per frame,
    /// so faster frame rates only allow narrower sheets. Limits are given as measured points (frame rate, total sweep voltage) at a
    /// reference number of sweeps per frame and are interpolated log-log between points (a power law, e.g. extent ~ 1/f^2 when the
    /// turn-around acceleration limits the mirror). Below the first point the first point's extent applies, above the last point
    /// no scan is allowed
    /// </summary>
    public class SheetScanLimits
    {
        /// <summary>
        /// The table used when the stored one cannot be read: the 100 Hz, 6 V limit that held before faster rates were allowed
        /// </summary>
        public const string FallbackTable = "100:6";

        /// <summary>
        /// Extents within this of a limit count as reaching it, so that slider values like 1.4999999 V or 1.5000001 V behave as 1.5 V
        /// </summary>
        private const double _voltsTolerance = 1e-6;

        private readonly (double hz, double volts)[] _points;

        /// <summary>
        /// The galvo sweeps per frame of the scan, divided by the sweeps per frame at which the table was measured.
        /// Frame rates are multiplied by this before they are looked up, so that the limits hold for the galvo sweep rate
        /// </summary>
        private readonly double _sweepRatio;

        /// <summary>
        /// The measured points (frame rate in Hz at the reference sweeps per frame, total sweep voltage), by ascending frame rate
        /// </summary>
        public IReadOnlyList<(double hz, double volts)> Points => _points;

        /// <summary>
        /// The highest frame rate any sheet can be scanned at (a zero-width sheet), rounded down to whole Hz
        /// </summary>
        public int HighestFrameRateHz => (int)Math.Floor(_points[^1].hz / _sweepRatio + 1e-9);

        /// <param name="points">Points (frame rate in Hz, total sweep voltage). Frame rates must be positive and distinct, extents positive and not increasing with frame rate</param>
        /// <param name="referenceSweepsPerFrame">The galvo sweeps per camera frame at which the points were measured</param>
        /// <param name="sweepsPerFrame">The galvo sweeps per camera frame of the scans the limits are applied to</param>
        public SheetScanLimits(IEnumerable<(double hz, double volts)> points, int referenceSweepsPerFrame, int sweepsPerFrame)
        {
            _points = points.OrderBy(p => p.hz).ToArray();
            if (_points.Length == 0)
                throw new ArgumentException("At least one point is needed.", nameof(points));
            for (int i = 0; i < _points.Length; i++)
            {
                if (!(_points[i].hz > 0) || !(_points[i].volts > 0) || double.IsInfinity(_points[i].hz) || double.IsInfinity(_points[i].volts))
                    throw new ArgumentException($"Point {i + 1} ({_points[i].hz} Hz, {_points[i].volts} V) is not positive.", nameof(points));
                if (i > 0 && _points[i].hz == _points[i - 1].hz)
                    throw new ArgumentException($"{_points[i].hz} Hz appears twice.", nameof(points));
                if (i > 0 && _points[i].volts > _points[i - 1].volts)
                    throw new ArgumentException($"The extent at {_points[i].hz} Hz is larger than at {_points[i - 1].hz} Hz.", nameof(points));
            }
            if (referenceSweepsPerFrame < 1 || sweepsPerFrame < 1)
                throw new ArgumentOutOfRangeException(nameof(sweepsPerFrame), "Sweeps per frame have to be at least 1.");
            _sweepRatio = (double)sweepsPerFrame / referenceSweepsPerFrame;
        }

        /// <summary>
        /// Reads a table like "100:6; 200:1.5; 300:0.7" (frame rate in Hz : total sweep voltage), with '.' as the decimal separator
        /// </summary>
        public static SheetScanLimits Parse(string table, int referenceSweepsPerFrame, int sweepsPerFrame)
        {
            if (string.IsNullOrWhiteSpace(table))
                throw new FormatException("The sheet extent table is empty.");
            var points = new List<(double, double)>();
            foreach (string entry in table.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string[] parts = entry.Split(':', StringSplitOptions.TrimEntries);
                if (parts.Length != 2
                    || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double hz)
                    || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double volts))
                    throw new FormatException($"'{entry}' is not of the form 'frame rate:volts', e.g. '200:1.5'.");
                points.Add((hz, volts));
            }
            return new SheetScanLimits(points, referenceSweepsPerFrame, sweepsPerFrame);
        }

        /// <summary>
        /// The widest total sweep voltage (right minus left edge) allowed at a camera frame rate. 0 above the highest measured rate
        /// </summary>
        public double MaxExtentVolts(double frameRateHz)
        {
            double hz = frameRateHz * _sweepRatio;
            if (hz <= _points[0].hz)
                return _points[0].volts;
            for (int i = 1; i < _points.Length; i++)
            {
                if (hz <= _points[i].hz)
                {
                    var (h0, v0) = _points[i - 1];
                    var (h1, v1) = _points[i];
                    double exponent = Math.Log(v1 / v0) / Math.Log(h1 / h0);
                    return v0 * Math.Pow(hz / h0, exponent);
                }
            }
            return 0;
        }

        /// <summary>
        /// Indicates whether a sheet of the given total sweep voltage may be scanned at a frame rate
        /// </summary>
        public bool Allows(double extentVolts, double frameRateHz)
        {
            double max = MaxExtentVolts(frameRateHz);
            return max > 0 && Math.Abs(extentVolts) <= max + _voltsTolerance;
        }

        /// <summary>
        /// The highest whole-number frame rate at which a sheet of the given total sweep voltage may be scanned, 0 if none
        /// </summary>
        public int MaxFrameRateHz(double extentVolts)
        {
            // The allowed extent falls with frame rate, so search downwards from the highest rate
            for (int hz = HighestFrameRateHz; hz >= 1; hz--)
            {
                if (Allows(extentVolts, hz))
                    return hz;
            }
            return 0;
        }

        /// <summary>
        /// The table in the form Parse reads
        /// </summary>
        public override string ToString()
        {
            return string.Join("; ", _points.Select(p => $"{p.hz.ToString(CultureInfo.InvariantCulture)}:{p.volts.ToString(CultureInfo.InvariantCulture)}"));
        }
    }
}
