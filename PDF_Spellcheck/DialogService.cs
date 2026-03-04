using Microsoft.Win32;
using Microsoft.WindowsAPICodePack.Dialogs;

namespace PDF_Spellcheck
{
    /// <summary>
    /// UI dialog helper — keeps MainWindow thin.
    /// Pure WPF (no WinForms).
    /// </summary>
    public static class DialogService
    {
        public static string? PickFile(string filter)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = filter,
                Multiselect = false
            };

            return dlg.ShowDialog() == true ? dlg.FileName : null;
        }

        public static string? PickFolder()
        {
            var dlg = new CommonOpenFileDialog
            {
                IsFolderPicker = true
            };

            return dlg.ShowDialog() == CommonFileDialogResult.Ok
                ? dlg.FileName
                : null;
        }
    }
}
