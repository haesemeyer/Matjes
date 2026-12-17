using Microsoft.Win32.SafeHandles;
using System;
using System.Buffers.Binary;
using System.IO;

namespace MatjesUtils
{
    /// <summary>
    /// Writes 16-bit grayscale frames of a fixed size as pages of an uncompressed, little-endian multi-page TIFF.
    /// Each page is written with a single positional write of its directory (IFD) followed by its pixels, so writing
    /// is limited only by the disk. Callers pass page buffers that reserve PageHeaderBytes in front of the pixels, which
    /// the writer fills with the page's directory. The file is a valid TIFF after every page: the directory of the last
    /// page always ends the chain and is only linked to the next page once that page is on disk.
    /// Classic TIFF uses 32-bit offsets, so files have to stay below 4 GB (see MaxFileBytes)
    /// </summary>
    public sealed class Tiff16Writer : IDisposable
    {
        #region Constants

        private const int _numTags = 11;

        /// <summary>
        /// Bytes in front of every page's pixels that hold its directory: entry count, entries and the offset of the next directory
        /// </summary>
        public const int PageHeaderBytes = 2 + _numTags * 12 + 4;

        private const int _fileHeaderBytes = 8;

        /// <summary>
        /// Classic TIFF addresses at most 4 GB
        /// </summary>
        public const long MaxFileBytes = uint.MaxValue;

        #endregion

        private readonly SafeFileHandle _handle;

        private readonly byte[] _blankPage;

        private readonly byte[] _nextOffset = new byte[4];

        private long _position = _fileHeaderBytes;

        private long _lastPageStart = -1;

        /// <summary>
        /// Creates the file. Fails if it already exists
        /// </summary>
        /// <param name="path">The file to create</param>
        /// <param name="width">Frame width in pixels</param>
        /// <param name="height">Frame height in pixels</param>
        public Tiff16Writer(string path, int width, int height)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
            Width = width;
            Height = height;
            FileName = path;
            _handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            var header = new byte[_fileHeaderBytes];
            header[0] = (byte)'I';
            header[1] = (byte)'I';
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(2), 42);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), _fileHeaderBytes);
            RandomAccess.Write(_handle, header, 0);
            _blankPage = new byte[PageBytes(width, height)];
        }

        #region Properties

        public string FileName { get; }

        public int Width { get; }

        public int Height { get; }

        /// <summary>
        /// The number of pages written
        /// </summary>
        public int NumPages { get; private set; }

        /// <summary>
        /// The current file size in bytes
        /// </summary>
        public long FileBytes => _position;

        public bool IsDisposed { get; private set; }

        #endregion

        #region Methods

        /// <summary>
        /// The size of a page buffer: directory followed by the pixels, rows packed without padding
        /// </summary>
        public static int PageBytes(int width, int height) => PageHeaderBytes + 2 * width * height;

        /// <summary>
        /// The file size after writing the given number of pages
        /// </summary>
        public static long FileBytesFor(int width, int height, long numPages) => _fileHeaderBytes + numPages * PageBytes(width, height);

        /// <summary>
        /// Writes one page
        /// </summary>
        /// <param name="pageBuffer">PageBytes(Width, Height) bytes: PageHeaderBytes the writer fills, then the pixels row by row as
        /// little-endian unsigned 16-bit values</param>
        public void WritePage(byte[] pageBuffer)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            ArgumentNullException.ThrowIfNull(pageBuffer);
            int pageBytes = PageBytes(Width, Height);
            if (pageBuffer.Length < pageBytes)
                throw new ArgumentException($"The page buffer needs {pageBytes} bytes.", nameof(pageBuffer));
            if (_position + pageBytes > MaxFileBytes)
                throw new IOException($"{FileName} would grow beyond the 4 GB TIFF limit. Start a new file.");
            long pageStart = _position;
            FillDirectory(pageBuffer.AsSpan(0, PageHeaderBytes), pageStart);
            RandomAccess.Write(_handle, new ReadOnlySpan<byte>(pageBuffer, 0, pageBytes), pageStart);
            // Link the previous page's directory to this one only now that this page is complete on disk
            if (_lastPageStart >= 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(_nextOffset, (uint)pageStart);
                RandomAccess.Write(_handle, _nextOffset, _lastPageStart + PageHeaderBytes - 4);
            }
            _lastPageStart = pageStart;
            _position = pageStart + pageBytes;
            NumPages++;
        }

        /// <summary>
        /// Writes a page of zeros, e.g. in place of a lost frame so that later frames keep their position in the file
        /// </summary>
        public void WriteBlankPage()
        {
            Array.Clear(_blankPage, 0, PageHeaderBytes);
            WritePage(_blankPage);
        }

        /// <summary>
        /// Writes the directory of a page that starts at the given file offset; its pixels follow the directory
        /// </summary>
        private void FillDirectory(Span<byte> d, long pageStart)
        {
            uint pixelOffset = (uint)(pageStart + PageHeaderBytes);
            uint pixelBytes = (uint)(2 * Width * Height);
            BinaryPrimitives.WriteUInt16LittleEndian(d, _numTags);
            // Entries have to be sorted by tag
            int i = 0;
            WriteEntry(d, i++, 256, _long, (uint)Width);         // ImageWidth
            WriteEntry(d, i++, 257, _long, (uint)Height);        // ImageLength
            WriteEntry(d, i++, 258, _short, 16);                 // BitsPerSample
            WriteEntry(d, i++, 259, _short, 1);                  // Compression: none
            WriteEntry(d, i++, 262, _short, 1);                  // PhotometricInterpretation: black is zero
            WriteEntry(d, i++, 273, _long, pixelOffset);         // StripOffsets: one strip per page
            WriteEntry(d, i++, 277, _short, 1);                  // SamplesPerPixel
            WriteEntry(d, i++, 278, _long, (uint)Height);        // RowsPerStrip
            WriteEntry(d, i++, 279, _long, pixelBytes);          // StripByteCounts
            WriteEntry(d, i++, 284, _short, 1);                  // PlanarConfiguration: contiguous
            WriteEntry(d, i++, 339, _short, 1);                  // SampleFormat: unsigned integer
            // The last directory ends the chain until the next page is written
            BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(2 + 12 * _numTags), 0);
        }

        private static void WriteEntry(Span<byte> directory, int index, ushort tag, ushort type, uint value)
        {
            var e = directory.Slice(2 + 12 * index, 12);
            BinaryPrimitives.WriteUInt16LittleEndian(e, tag);
            BinaryPrimitives.WriteUInt16LittleEndian(e.Slice(2), type);
            BinaryPrimitives.WriteUInt32LittleEndian(e.Slice(4), 1); // count
            // Values that fit into 4 bytes are stored in the entry itself, left-aligned
            e.Slice(8, 4).Clear();
            if (type == _short)
                BinaryPrimitives.WriteUInt16LittleEndian(e.Slice(8), (ushort)value);
            else
                BinaryPrimitives.WriteUInt32LittleEndian(e.Slice(8), value);
        }

        private const ushort _short = 3;

        private const ushort _long = 4;

        #endregion

        #region IDisposable

        public void Dispose()
        {
            if (IsDisposed)
                return;
            IsDisposed = true;
            _handle.Dispose();
        }

        #endregion
    }
}
