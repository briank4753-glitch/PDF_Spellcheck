using Microsoft.Win32;
using System.Windows.Forms;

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
            using var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "Select a folder",
                UseDescriptionForTitle = true
            };

            var result = dialog.ShowDialog();

            return result == System.Windows.Forms.DialogResult.OK
                ? dialog.SelectedPath
                : null;
        }
    }
}
