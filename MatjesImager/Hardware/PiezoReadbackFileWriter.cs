using MatjesUtils;
using System;
using System.IO;
using System.Threading;

namespace MatjesImager.Hardware
{
    /// <summary>
    /// Saves the piezo read-back of a whole scan to a raw file of little-endian 32-bit floats (volts), one per read-back sample.
    /// Sample k belongs to the scan's analog output samples from k * Microscope.HardwareReadSamplesToAverage onwards, so camera
    /// frame f spans samples f * SamplesPerFrame / HardwareReadSamplesToAverage up to the next frame's.
    /// Lost samples are filled with NaN so that the sample index keeps lining up with the scan
    /// </summary>
    public sealed class PiezoReadbackFileWriter : IAnalogProcessor<Tuple<long, double>>, IDisposable
    {
        private readonly BinaryWriter _writer;

        private CancellationTokenSource? _cancellationTokenSource;

        private System.Threading.Tasks.Task? _consumeTask;

        private long _numWritten = 0;

        private long _missingSamples = 0;

        private volatile Exception? _error;

        /// <param name="path">The file to create</param>
        public PiezoReadbackFileWriter(string path)
        {
            FileName = path;
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16);
            _writer = new BinaryWriter(stream);
        }

        public string FileName { get; }

        /// <summary>
        /// Samples written, NaN fills included
        /// </summary>
        public long NumWritten => Interlocked.Read(ref _numWritten);

        /// <summary>
        /// Samples that were lost and written as NaN
        /// </summary>
        public long MissingSamples => Interlocked.Read(ref _missingSamples);

        /// <summary>
        /// The first write error, after which nothing more is written
        /// </summary>
        public Exception? Error => _error;

        public void Start(ProducerConsumer<Tuple<long, double>> queue)
        {
            if (_consumeTask != null)
                throw new InvalidOperationException("A read-back writer can only be started once");
            _cancellationTokenSource = new CancellationTokenSource();
            var token = _cancellationTokenSource.Token;
            _consumeTask = System.Threading.Tasks.Task.Run(() => ConsumeLoop(token, queue));
        }

        private void ConsumeLoop(CancellationToken token, ProducerConsumer<Tuple<long, double>> queue)
        {
            while (!token.IsCancellationRequested)
            {
                Tuple<long, double> sample;
                try
                {
                    sample = queue.Consume(token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                if (_error != null)
                    continue; // Keep draining so the stream does not overflow
                try
                {
                    long expected = _numWritten;
                    if (sample.Item1 < expected)
                        continue; // Repeated index, should not happen
                    while (expected < sample.Item1)
                    {
                        _writer.Write(float.NaN);
                        expected++;
                        Interlocked.Increment(ref _missingSamples);
                    }
                    _writer.Write((float)sample.Item2);
                    Interlocked.Exchange(ref _numWritten, expected + 1);
                }
                catch (Exception ex)
                {
                    _error = ex;
                }
            }
        }

        public void Stop()
        {
            if (_consumeTask == null || _consumeTask.IsCompleted)
                return;
            _cancellationTokenSource?.Cancel();
            _consumeTask.Wait();
        }

        public void Dispose()
        {
            Stop();
            _cancellationTokenSource?.Dispose();
            try { _writer.Dispose(); }
            catch (Exception ex) { _error ??= ex; }
        }
    }
}
