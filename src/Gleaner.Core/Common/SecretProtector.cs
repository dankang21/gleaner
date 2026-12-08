using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Gleaner.Core.Common;

/// <summary>
/// Protects secrets (server passwords) with Windows DPAPI for the current user, so settings.json
/// never contains plain-text passwords. Protected values look like "dpapi:BASE64".
/// </summary>
public static class SecretProtector
{
    private const string Prefix = "dpapi:";
    private static readonly byte[] Entropy = "Gleaner.ServerPassword.v1"u8.ToArray();

    public static string Protect(string plain)
    {
        ArgumentNullException.ThrowIfNull(plain);
        if (plain.Length == 0) return Prefix;
        var data = Encoding.UTF8.GetBytes(plain);
        return Prefix + Convert.ToBase64String(Transform(data, protect: true));
    }

    /// <summary>
    /// Returns the plain text. A value without the "dpapi:" prefix is not encrypted and is returned unchanged: a password
    /// typed into settings.json by hand (the settings store encrypts it when it loads the file) or one that Windows could
    /// not encrypt. Returns "" when the value cannot be decrypted (e.g. settings copied from another Windows account).
    /// </summary>
    public static string Unprotect(string protectedValue)
    {
        ArgumentNullException.ThrowIfNull(protectedValue);
        if (!protectedValue.StartsWith(Prefix, StringComparison.Ordinal)) return protectedValue;
        if (protectedValue.Length == Prefix.Length) return "";
        try
        {
            var bytes = Convert.FromBase64String(protectedValue[Prefix.Length..]);
            return Encoding.UTF8.GetString(Transform(bytes, protect: false));
        }
        catch (Exception ex) when (ex is FormatException or Win32Exception)
        {
            return "";
        }
    }

    public static bool IsProtected(string? value) => value?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    private static unsafe byte[] Transform(byte[] input, bool protect)
    {
        fixed (byte* pIn = input)
        fixed (byte* pEntropy = Entropy)
        {
            var inBlob = new DataBlob { cbData = input.Length, pbData = (IntPtr)pIn };
            var entropyBlob = new DataBlob { cbData = Entropy.Length, pbData = (IntPtr)pEntropy };
            var outBlob = default(DataBlob);
            bool ok = protect
                ? CryptProtectData(ref inBlob, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref outBlob);
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
    }

    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob pDataIn, string? szDataDescr, ref DataBlob pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr, ref DataBlob pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
