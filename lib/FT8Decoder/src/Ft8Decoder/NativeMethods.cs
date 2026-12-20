using System.Reflection;
using System.Runtime.InteropServices;

namespace Ft8Decoder;

/// <summary>Binding P/Invoke verso ft8wsjtx.dll (native\capi\ft8_capi.f90).</summary>
internal static unsafe partial class NativeMethods
{
    public const string Lib = "ft8wsjtx";

    static NativeMethods()
    {
        // Le DLL sono copiate in runtimes\win-x64\native accanto all'assembly.
        NativeLibrary.SetDllImportResolver(typeof(NativeMethods).Assembly, Resolve);
    }

    private static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native");
        if (name == Dsp.Fftw.Lib)
        {
            var f = Path.Combine(dir, "libfftw3f-3.dll");
            return File.Exists(f) && NativeLibrary.TryLoad(f, out var hf) ? hf : IntPtr.Zero;
        }
        if (name != Lib) return IntPtr.Zero;
        // libfftw3f-3.dll va caricata prima, dalla stessa cartella
        var fftw = Path.Combine(dir, "libfftw3f-3.dll");
        if (File.Exists(fftw)) NativeLibrary.TryLoad(fftw, out _);
        var full = Path.Combine(dir, "ft8wsjtx.dll");
        return File.Exists(full) && NativeLibrary.TryLoad(full, out var h) ? h : IntPtr.Zero;
    }

    // void cb(void* user, int snr, float dt, float freq, float sync, int nap, float qual, const char* msg)
    [LibraryImport(Lib, EntryPoint = "ft8w_decode")]
    public static partial int Decode(
        short* iwave, int nutc, int nfqso, int nfa, int nfb, int ndepth, int lapon, int nqsoprog,
        byte* mycall, byte* hiscall, byte* hisgrid,
        delegate* unmanaged[Cdecl]<IntPtr, int, float, float, float, int, float, byte*, void> cb,
        IntPtr user);

    [LibraryImport(Lib, EntryPoint = "ft8w_version")]
    public static partial int Version();

    [LibraryImport(Lib, EntryPoint = "ft8w_set_fft_patience")]
    public static partial void SetFftPatience(int patience);
}
