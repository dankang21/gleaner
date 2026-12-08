using System.Runtime.InteropServices;

namespace Gleaner.Views;

/// <summary>
/// While an IME (Korean in Hangul mode) composes, key messages arrive as VK_PROCESSKEY. Lists disable the IME, but
/// some configurations still deliver it; <see cref="Resolve"/> recovers the real key so shortcuts keep working.
/// </summary>
internal static class ImeKeyHelper
{
    /// <summary>Returns <paramref name="keyData"/> with Keys.ProcessKey replaced by the real virtual key (modifiers kept).</summary>
    public static Keys Resolve(Control control, Keys keyData)
    {
        if ((keyData & Keys.KeyCode) != Keys.ProcessKey || !control.IsHandleCreated) return keyData;
        uint vk = ImmGetVirtualKey(control.Handle);
        if (vk is 0 or >= 0xFF || vk == (uint)Keys.ProcessKey) return keyData;
        return (Keys)vk | (keyData & Keys.Modifiers);
    }

    [DllImport("imm32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint ImmGetVirtualKey(IntPtr hWnd);
}
