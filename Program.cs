namespace TrashCleaner;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        string root = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (args is ["--apply-update", string owner] && int.TryParse(owner, out int parentId))
            return DesktopUpdate.RunWorker(root, parentId);

        try
        {
            if (args is ["--after-update", string worker] && int.TryParse(worker, out int workerId))
                DesktopUpdate.WaitForExit(workerId);

            using Mutex mutex = DesktopUpdate.AcquireMutex(root);
            try
            {
                try
                {
                    if (DesktopUpdate.RecoverOrArchive(root))
                        return 0;
                }
                catch (Exception error)
                {
                    MessageBox.Show($"Nie udało się obsłużyć plików aktualizacji. {error.Message}", "Trash cleaner",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                Application.Run(new MainForm());
                return 0;
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "Trash cleaner", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
