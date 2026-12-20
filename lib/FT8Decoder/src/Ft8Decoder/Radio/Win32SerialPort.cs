using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Ft8Decoder.Radio;

/// <summary>Trasporto a byte per il CI-V (porta seriale vera o radio simulata nei test).</summary>
internal interface ICivTransport : IDisposable
{
    void Write(ReadOnlySpan<byte> data);
    /// <summary>Legge i byte disponibili, attendendo al massimo <paramref name="timeoutMs"/> il primo.</summary>
    int Read(Span<byte> buffer, int timeoutMs);
    void DiscardInput();
}

/// <summary>
/// Porta seriale con le API di Windows, senza dipendenze: 8N1, nessun controllo di flusso,
/// DTR e RTS sempre spenti (sulle radio Icom possono essere configurati per andare in
/// trasmissione o manipolare il CW).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class Win32SerialPort : ICivTransport
{
    private readonly SafeFileHandle _h;
    private int _lastTimeout = -1;

    public Win32SerialPort(string port, int baud)
    {
        string path = port.StartsWith(@"\\.\", StringComparison.Ordinal) ? port : @"\\.\" + port;
        _h = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, 0, 0, OPEN_EXISTING, 0, 0);
        if (_h.IsInvalid) throw new IOException($"{port}: impossibile aprire la porta ({new Win32Exception(Marshal.GetLastWin32Error()).Message})");
        try
        {
            // prima di tutto DTR e RTS bassi
            EscapeCommFunction(_h, CLRDTR);
            EscapeCommFunction(_h, CLRRTS);
            var dcb = new Dcb { DCBlength = (uint)sizeof(Dcb) };
            if (!GetCommState(_h, &dcb)) throw Error(port, "GetCommState");
            dcb.BaudRate = (uint)baud;
            dcb.Flags = 1;          // fBinary; DTR_CONTROL_DISABLE, RTS_CONTROL_DISABLE, niente flusso
            dcb.ByteSize = 8;
            dcb.Parity = 0;         // NOPARITY
            dcb.StopBits = 0;       // ONESTOPBIT
            if (!SetCommState(_h, &dcb)) throw Error(port, "SetCommState");
            EscapeCommFunction(_h, CLRDTR);
            EscapeCommFunction(_h, CLRRTS);
            DiscardInput();
        }
        catch
        {
            _h.Dispose();
            throw;
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        fixed (byte* p = data)
        {
            if (!WriteFile(_h, p, (uint)data.Length, out uint n, 0) || n != data.Length)
                throw new IOException($"scrittura sulla porta seriale non riuscita ({n}/{data.Length} byte)");
        }
    }

    public int Read(Span<byte> buffer, int timeoutMs)
    {
        if (timeoutMs != _lastTimeout)
        {
            // ritorna subito con i byte presenti, altrimenti attende il primo fino a timeoutMs
            var t = new CommTimeouts
            {
                ReadIntervalTimeout = uint.MaxValue, ReadTotalTimeoutMultiplier = uint.MaxValue,
                ReadTotalTimeoutConstant = (uint)Math.Max(1, timeoutMs), WriteTotalTimeoutConstant = 1000,
            };
            if (!SetCommTimeouts(_h, &t)) throw new IOException("SetCommTimeouts non riuscita");
            _lastTimeout = timeoutMs;
        }
        fixed (byte* p = buffer)
        {
            if (!ReadFile(_h, p, (uint)buffer.Length, out uint n, 0)) throw new IOException("lettura dalla porta seriale non riuscita");
            return (int)n;
        }
    }

    public void DiscardInput() => PurgeComm(_h, PURGE_RXCLEAR | PURGE_RXABORT);

    public void Dispose()
    {
        if (_h.IsClosed) return;
        EscapeCommFunction(_h, CLRDTR);
        EscapeCommFunction(_h, CLRRTS);
        _h.Dispose();
    }

    private static IOException Error(string port, string what) =>
        new($"{port}: {what} ({new Win32Exception(Marshal.GetLastWin32Error()).Message})");

    // ------------------------------------------------------------------ kernel32

    private const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, OPEN_EXISTING = 3;
    private const uint CLRRTS = 4, CLRDTR = 6, PURGE_RXABORT = 2, PURGE_RXCLEAR = 8;

    [StructLayout(LayoutKind.Sequential)]
    private struct Dcb
    {
        public uint DCBlength, BaudRate, Flags;
        public ushort wReserved, XonLim, XoffLim;
        public byte ByteSize, Parity, StopBits;
        public sbyte XonChar, XoffChar, ErrorChar, EofChar, EvtChar;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CommTimeouts
    {
        public uint ReadIntervalTimeout, ReadTotalTimeoutMultiplier, ReadTotalTimeoutConstant,
            WriteTotalTimeoutMultiplier, WriteTotalTimeoutConstant;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCommState(SafeFileHandle h, Dcb* dcb);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetCommState(SafeFileHandle h, Dcb* dcb);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetCommTimeouts(SafeFileHandle h, CommTimeouts* t);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EscapeCommFunction(SafeFileHandle h, uint func);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PurgeComm(SafeFileHandle h, uint flags);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadFile(SafeFileHandle h, byte* buf, uint n, out uint read, nint overlapped);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteFile(SafeFileHandle h, byte* buf, uint n, out uint written, nint overlapped);
}
