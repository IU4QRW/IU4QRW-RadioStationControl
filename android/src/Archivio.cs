using System.Text;
using System.Text.Json;
using Android.Content;
using Android.Runtime;
using Android.Security.Keystore;
using DualRigControl.Storage;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;

namespace IU4QRW.Remoto;

/// <summary>Come si raggiunge un apparato.</summary>
public enum Via { Station, IcomLan, RotorNetwork }

/// <summary>Un apparato salvato sul telefono. La password è cifrata con una chiave che resta nel telefono.</summary>
public sealed class SavedDevice
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "";
    public DeviceKind Kind { get; set; }
    public Via Via { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string User { get; set; } = "";
    public string Secret { get; set; } = "";
    /// <summary>L'identificativo dell'apparato sulla stazione.</summary>
    public string StationDevice { get; set; } = "";
}

public sealed class SavedData
{
    public string BaseId { get; set; } = "telefono-" + Guid.NewGuid().ToString("N")[..8];
    public List<SavedDevice> Devices { get; set; } = new();
    public int Volume { get; set; } = 80;
    public int MicGain { get; set; } = 100;
    public int TuneStep { get; set; } = 100;
    /// <summary>Dove si trova l'antenna, per puntare il rotore con un locatore.</summary>
    public string Position { get; set; } = "";
}

public static class Archive
{
    private const string FileName = "apparati.json";
    private const string KeyName = "iu4qrw-password";

    public static SavedData Load(Context context)
    {
        try
        {
            var path = Path.Combine(context.FilesDir!.AbsolutePath, FileName);
            if (File.Exists(path)) return JsonSerializer.Deserialize<SavedData>(File.ReadAllText(path)) ?? new SavedData();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return new SavedData();
    }

    public static void Save(Context context, SavedData data)
    {
        try
        {
            var path = Path.Combine(context.FilesDir!.AbsolutePath, FileName);
            File.WriteAllText(path + ".nuovo", JsonSerializer.Serialize(data));
            File.Move(path + ".nuovo", path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ---------- Password: AES-GCM con una chiave del «portachiavi» di Android ----------

    private static ISecretKey Key()
    {
        var store = KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load(null);
        // Un oggetto Java va «convertito» con JavaCast: il cast di C# non basta.
        if (store.GetKey(KeyName, null) is { } existing) return existing.JavaCast<ISecretKey>()!;
        var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, "AndroidKeyStore")!;
        generator.Init(new KeyGenParameterSpec.Builder(KeyName, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .Build());
        return generator.GenerateKey()!;
    }

    public static string Protect(string password)
    {
        var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        cipher.Init(Javax.Crypto.CipherMode.EncryptMode, Key());
        var iv = cipher.GetIV()!;
        var data = cipher.DoFinal(Encoding.UTF8.GetBytes(password))!;
        return Convert.ToBase64String(iv) + ":" + Convert.ToBase64String(data);
    }

    /// <summary>La password, o "" se non si può più leggere (va riscritta).</summary>
    public static string Reveal(string secret)
    {
        try
        {
            var parts = secret.Split(':');
            if (parts.Length != 2) return "";
            var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
            cipher.Init(Javax.Crypto.CipherMode.DecryptMode, Key(), new GCMParameterSpec(128, Convert.FromBase64String(parts[0])));
            return Encoding.UTF8.GetString(cipher.DoFinal(Convert.FromBase64String(parts[1]))!);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or Java.Lang.Exception) { return ""; }
    }
}
