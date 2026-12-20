using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Ft8Decoder.Dsp;

/// <summary>Funzioni UCRT usate dal codice Q65 compilato con mingw.</summary>
internal static partial class Crt
{
    [LibraryImport("ucrtbase", EntryPoint = "expf")]
    [SuppressGCTransition]
    public static partial float Expf(float x);

    [LibraryImport("ucrtbase", EntryPoint = "logf")]
    [SuppressGCTransition]
    public static partial float Logf(float x);

    [LibraryImport("ucrtbase", EntryPoint = "cosf")]
    [SuppressGCTransition]
    public static partial float Cosf(float x);

    [LibraryImport("ucrtbase", EntryPoint = "sinf")]
    [SuppressGCTransition]
    public static partial float Sinf(float x);

    [LibraryImport("ucrtbase", EntryPoint = "atan2f")]
    [SuppressGCTransition]
    public static partial float Atan2f(float y, float x);

    [LibraryImport("ucrtbase", EntryPoint = "cos")]
    [SuppressGCTransition]
    public static partial double Cos(double x);

    [LibraryImport("ucrtbase", EntryPoint = "sin")]
    [SuppressGCTransition]
    public static partial double Sin(double x);

    /// <summary>x**n con esponente intero, come __powisf2 di libgcc (quadrati ripetuti).</summary>
    public static float PowI(float x, int m)
    {
        uint n = m < 0 ? (uint)-m : (uint)m;
        float y = (n % 2) != 0 ? x : 1;
        while ((n >>= 1) != 0)
        {
            x = x * x;
            if ((n % 2) != 0) y = y * x;
        }
        return m < 0 ? 1 / y : y;
    }
}
