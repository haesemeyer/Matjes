using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Threading;

namespace MatjesUtils
{
    /// <summary>
    /// Why a saved frame holds no image
    /// </summary>
    public enum SavedFrameStatus
    {
        /// <summary>The frame was saved</summary>
        Ok = 0,
        /// <summary>The camera overwrote the frame before it could be saved. A blank page stands in for it</summary>
        Lost = 1,
        /// <summary>The write buffer was full. A blank page stands in for it</summary>
        Dropped = 2,
    }

    /// <summary>
    /// Saves the kept planes of a volume scan as 16-bit multi-page TIFFs in which the planes of each volume follow each other
    /// (page = volume * PlanesPerVolume + plane), the layout Suite2P reads with nplanes = PlanesPerVolume.
    /// Files are split at whole volumes so that each stays below a size limit; file names sort in recording order.
    /// Frames are copied into a pool of page buffers and written on a background thread, so adding a frame never waits for
    /// the disk. When the pool is used up, or a frame was lost upstream, a blank page is written in its place so that the
    /// plane order of all later frames holds. Every page is listed in a tab-separated frame log next to the TIFFs
    /// </summary>
    public sealed unsafe class VolumeStackWriter : IDisposable
    {
        private readonly struct PendingPage
        {
            public PendingPage(byte[]? buffer, long frameNumber, long volume, int plane, double timestampSec, SavedFrameStatus status)
            {
                Buffer = buffer;
                FrameNumber = frameNumber;
                Volume = volume;
                Plane = plane;
                TimestampSec = timestampSec;
                Status = status;
            }

            public byte[]? Buffer { get; }
            public long FrameNumber { get; }
            public long Volume { get; }
            public int Plane { get; }
            public double TimestampSec { get; }
            public SavedFrameStatus Status { get; }
        }

        private readonly BlockingCollection<PendingPage> _queue = new BlockingCollection<PendingPage>();

        private readonly ConcurrentBag<byte[]> _freeBuffers = new ConcurrentBag<byte[]>();

        private readonly int _maxBuffers;

        private int _allocatedBuffers = 0;

        private readonly Thread _writeThread;

        private Tiff16Writer? _file;

        private int _fileIndex = -1;

        private readonly StreamWriter _log;

        private long _pagesWritten = 0;

        private long _bytesWritten = 0;

        private long _blankPages = 0;

        private long _droppedFrames = 0;

        private long _lostFrames = 0;

        private long _queued = 0;

        private volatile Exception? _error;

        private bool _completed = false;

        /// <param name="folder">The folder that receives the TIFFs and the frame log. Has to exist</param>
        /// <param name="filePrefix">TIFF names are prefix_0000.tif, prefix_0001.tif, ...</param>
        /// <param name="width">Frame width in pixels</param>
        /// <param name="height">Frame height in pixels</param>
        /// <param name="planesPerVolume">The number of kept planes per volume</param>
        /// <param name="maxFileBytes">Files are split at whole volumes below this size (at least one volume per file)</param>
        /// <param name="maxBufferBytes">Memory for page buffers waiting to be written</param>
        public VolumeStackWriter(string folder, string filePrefix, int width, int height, int planesPerVolume, long maxFileBytes, long maxBufferBytes)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(planesPerVolume, 1);
            if (!Directory.Exists(folder))
                throw new DirectoryNotFoundException($"{folder} does not exist.");
            Folder = folder;
            FilePrefix = filePrefix;
            Width = width;
            Height = height;
            PlanesPerVolume = planesPerVolume;
            PageBytes = Tiff16Writer.PageBytes(width, height);
            long limit = Math.Min(maxFileBytes, Tiff16Writer.MaxFileBytes);
            long volumeBytes = (long)PageBytes * planesPerVolume;
            VolumesPerFile = (int)Math.Max(1, (limit - 8) / volumeBytes);
            if (Tiff16Writer.FileBytesFor(width, height, (long)planesPerVolume * VolumesPerFile) > Tiff16Writer.MaxFileBytes)
                throw new ArgumentException("One volume does not fit into a single TIFF file. Use a smaller ROI or fewer planes.");
            _maxBuffers = (int)Math.Max(planesPerVolume, maxBufferBytes / PageBytes);
            _log = new StreamWriter(Path.Combine(folder, FrameLogName), false, new System.Text.UTF8Encoding(false), 1 << 16);
            _log.WriteLine("page\tfile\tfile_page\tframe_number\tvolume\tplane\tcamera_time_s\tstatus");
            _writeThread = new Thread(WriteLoop) { IsBackground = true, Name = "Volume stack writer", Priority = ThreadPriority.AboveNormal };
            _writeThread.Start();
        }

        #region Properties

        /// <summary>
        /// Name of the frame log in the folder: one line per page with its file, camera frame number, volume, plane, camera time and status
        /// </summary>
        public const string FrameLogName = "frames.tsv";

        public string Folder { get; }

        public string FilePrefix { get; }

        public int Width { get; }

        public int Height { get; }

        public int PlanesPerVolume { get; }

        /// <summary>
        /// Bytes per page on disk (directory and pixels)
        /// </summary>
        public int PageBytes { get; }

        /// <summary>
        /// Whole volumes per TIFF file
        /// </summary>
        public int VolumesPerFile { get; }

        /// <summary>
        /// The most frames that can wait in memory for the disk
        /// </summary>
        public int MaxBufferedFrames => _maxBuffers;

        /// <summary>
        /// Pages on disk, blank ones included
        /// </summary>
        public long PagesWritten => Interlocked.Read(ref _pagesWritten);

        /// <summary>
        /// Bytes written to the TIFFs so far
        /// </summary>
        public long BytesWritten => Interlocked.Read(ref _bytesWritten);

        /// <summary>
        /// Blank pages written in place of lost or dropped frames
        /// </summary>
        public long BlankPages => Interlocked.Read(ref _blankPages);

        /// <summary>
        /// Frames that could not be buffered because the disk did not keep up
        /// </summary>
        public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

        /// <summary>
        /// Frames reported lost before they reached the writer
        /// </summary>
        public long LostFrames => Interlocked.Read(ref _lostFrames);

        /// <summary>
        /// Frames waiting to be written
        /// </summary>
        public long Backlog => Interlocked.Read(ref _queued);

        /// <summary>
        /// The first write error, after which nothing more is written. Null while all is well
        /// </summary>
        public Exception? Error => _error;

        /// <summary>
        /// The number of TIFF files started
        /// </summary>
        public int NumFiles => _fileIndex + 1;

        #endregion

        #region Methods

        /// <summary>
        /// The name of the n-th TIFF file
        /// </summary>
        public string FileName(int index) => $"{FilePrefix}_{index:D4}.tif";

        /// <summary>
        /// Copies a frame into a page buffer and queues it. Never waits for the disk: if no buffer is free a blank page is
        /// queued instead and the frame counts as dropped. Frames have to arrive in page order (volume by volume, plane by plane)
        /// </summary>
        /// <param name="pixels">The first pixel of the frame</param>
        /// <param name="rowBytes">Bytes from one row of the frame to the next</param>
        /// <param name="frameNumber">The camera frame number, for the frame log</param>
        /// <param name="volume">The volume of the frame, for the frame log</param>
        /// <param name="plane">The kept plane of the frame (0 is the first kept plane), for the frame log</param>
        /// <param name="timestampSec">The camera timestamp, for the frame log</param>
        /// <returns>False if the frame was dropped</returns>
        public bool AddFrame(IntPtr pixels, int rowBytes, long frameNumber, long volume, int plane, double timestampSec)
        {
            if (_completed)
                throw new InvalidOperationException("The writer was completed.");
            byte[]? buffer = RentBuffer();
            if (buffer == null)
            {
                Interlocked.Increment(ref _droppedFrames);
                Enqueue(new PendingPage(null, frameNumber, volume, plane, timestampSec, SavedFrameStatus.Dropped));
                return false;
            }
            int packedRowBytes = 2 * Width;
            fixed (byte* dst = buffer)
            {
                byte* src = (byte*)pixels;
                byte* d = dst + Tiff16Writer.PageHeaderBytes;
                if (rowBytes == packedRowBytes)
                    Buffer.MemoryCopy(src, d, (long)packedRowBytes * Height, (long)packedRowBytes * Height);
                else
                    for (int y = 0; y < Height; y++)
                        Buffer.MemoryCopy(src + (long)y * rowBytes, d + (long)y * packedRowBytes, packedRowBytes, packedRowBytes);
            }
            Enqueue(new PendingPage(buffer, frameNumber, volume, plane, timestampSec, SavedFrameStatus.Ok));
            return true;
        }

        /// <summary>
        /// Queues a blank page for a frame that was lost before it reached the writer, so that later frames keep their plane
        /// </summary>
        public void AddLostFrame(long frameNumber, long volume, int plane)
        {
            if (_completed)
                throw new InvalidOperationException("The writer was completed.");
            Interlocked.Increment(ref _lostFrames);
            Enqueue(new PendingPage(null, frameNumber, volume, plane, double.NaN, SavedFrameStatus.Lost));
        }

        /// <summary>
        /// Writes everything still queued, closes the files and returns once all is on disk. No frames can be added afterwards
        /// </summary>
        public void Complete()
        {
            if (_completed)
                return;
            _completed = true;
            _queue.CompleteAdding();
            _writeThread.Join();
        }

        private void Enqueue(PendingPage page)
        {
            Interlocked.Increment(ref _queued);
            _queue.Add(page);
        }

        private byte[]? RentBuffer()
        {
            if (_freeBuffers.TryTake(out var buffer))
                return buffer;
            // Allocate lazily up to the limit so that short or slow recordings do not reserve all the memory
            if (Interlocked.Increment(ref _allocatedBuffers) <= _maxBuffers)
            {
                try
                {
                    return GC.AllocateUninitializedArray<byte>(PageBytes, pinned: false);
                }
                catch (OutOfMemoryException) { }
            }
            Interlocked.Decrement(ref _allocatedBuffers);
            return null;
        }

        private void WriteLoop()
        {
            foreach (var page in _queue.GetConsumingEnumerable())
            {
                try
                {
                    if (_error == null)
                        WritePage(page);
                }
                catch (Exception ex)
                {
                    // Keep draining the queue so that buffers are released, but write nothing more
                    _error = ex;
                }
                finally
                {
                    if (page.Buffer != null)
                        _freeBuffers.Add(page.Buffer);
                    Interlocked.Decrement(ref _queued);
                }
            }
            try
            {
                _file?.Dispose();
                _log.Flush();
                _log.Dispose();
            }
            catch (Exception ex)
            {
                _error ??= ex;
            }
        }

        private void WritePage(PendingPage page)
        {
            long index = _pagesWritten;
            int framesPerFile = VolumesPerFile * PlanesPerVolume;
            if (index % framesPerFile == 0)
            {
                _file?.Dispose();
                _fileIndex++;
                _file = new Tiff16Writer(Path.Combine(Folder, FileName(_fileIndex)), Width, Height);
                _log.Flush();
            }
            int filePage = _file!.NumPages;
            if (page.Buffer != null)
                _file.WritePage(page.Buffer);
            else
            {
                _file.WriteBlankPage();
                Interlocked.Increment(ref _blankPages);
            }
            Interlocked.Increment(ref _pagesWritten);
            Interlocked.Add(ref _bytesWritten, PageBytes);
            _log.Write(index.ToString(CultureInfo.InvariantCulture));
            _log.Write('\t');
            _log.Write(FileName(_fileIndex));
            _log.Write('\t');
            _log.Write(filePage.ToString(CultureInfo.InvariantCulture));
            _log.Write('\t');
            _log.Write(page.FrameNumber.ToString(CultureInfo.InvariantCulture));
            _log.Write('\t');
            _log.Write(page.Volume.ToString(CultureInfo.InvariantCulture));
            _log.Write('\t');
            _log.Write(page.Plane.ToString(CultureInfo.InvariantCulture));
            _log.Write('\t');
            _log.Write(double.IsNaN(page.TimestampSec) ? "" : page.TimestampSec.ToString("F6", CultureInfo.InvariantCulture));
            _log.Write('\t');
            _log.WriteLine(page.Status switch { SavedFrameStatus.Lost => "lost", SavedFrameStatus.Dropped => "dropped", _ => "ok" });
        }

        #endregion

        #region IDisposable

        public void Dispose()
        {
            Complete();
            _queue.Dispose();
        }

        #endregion
    }
}
