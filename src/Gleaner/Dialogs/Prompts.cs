using Gleaner.Util;

namespace Gleaner.Dialogs;

/// <summary>Task-dialog based questions shared by the dialogs and views.</summary>
internal static class Prompts
{
    /// <summary>
    /// Asks for confirmation with an extra check box (e.g. "Also delete the downloaded files").
    /// Returns null when the user cancels, otherwise the state of the check box.
    /// </summary>
    public static bool? ConfirmWithOption(IWin32Window? owner, string heading, string text, string confirmText,
        string optionText, bool optionChecked, TaskDialogIcon? icon = null)
    {
        var confirm = new TaskDialogButton(confirmText);
        var page = new TaskDialogPage
        {
            Caption = UiUtil.AppName,
            Heading = heading,
            Text = text,
            Icon = icon ?? TaskDialogIcon.Warning,
            AllowCancel = true,
            Verification = new TaskDialogVerificationCheckBox(optionText, optionChecked),
            DefaultButton = confirm,
        };
        page.Buttons.Add(confirm);
        page.Buttons.Add(TaskDialogButton.Cancel);

        var result = owner is null
            ? TaskDialog.ShowDialog(page)
            : TaskDialog.ShowDialog(owner, page);
        return ReferenceEquals(result, confirm) ? page.Verification.Checked : null;
    }

    /// <summary>The top-level window that should own a message box shown from <paramref name="control"/>.</summary>
    public static IWin32Window? OwnerOf(Control control)
    {
        var form = control.FindForm();
        return form is { IsHandleCreated: true } ? form : control.IsHandleCreated ? control : null;
    }
}
