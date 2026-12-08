namespace Gleaner.Util;

/// <summary>
/// Keyboard shortcuts under an IME (e.g. the Korean IME in Hangul mode): keys the IME takes for composition arrive as
/// <see cref="Keys.ProcessKey"/>. <see cref="Resolve(Control, KeyEventArgs)"/> maps them back to the real virtual key
/// with ImmGetVirtualKey, so single-letter shortcuts keep working. Must be called while the key message is processed
/// (inside KeyDown / ProcessCmdKey).
/// </summary>
internal static class ImeKeys
{
    /// <summary>The key data of <paramref name="e"/>, with <see cref="Keys.ProcessKey"/> replaced by the real key.</summary>
    public static Keys Resolve(Control control, KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(e);
        if (e.KeyCode != Keys.ProcessKey || !control.IsHandleCreated) return e.KeyData;
        return Resolve(control.Handle, e.KeyData);
    }

    /// <summary>Same as <see cref="Resolve(Control, KeyEventArgs)"/> for a raw window handle and key data.</summary>
    public static Keys Resolve(IntPtr hwnd, Keys keyData)
    {
        if ((keyData & Keys.KeyCode) != Keys.ProcessKey || hwnd == IntPtr.Zero) return keyData;
        uint vk;
        try
        {
            vk = NativeMethods.ImmGetVirtualKey(hwnd);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return keyData;
        }
        if (vk == 0 || vk == NativeMethods.VK_PROCESSKEY || vk > 0xFF) return keyData;
        return (Keys)vk | (keyData & Keys.Modifiers);
    }
}
