namespace StrataStudio;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            LogFatalException("UIThread", e.Exception);
            MessageBox.Show(
                $"Strata Studio encountered an unexpected error:\n\n{e.Exception.Message}\n\nDetails saved to crash.log.",
                "Strata Studio Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                LogFatalException("UnhandledDomain", ex);
            }
        };

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }

    private static void LogFatalException(string source, Exception ex)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "rusting_strata",
                "studio");
            Directory.CreateDirectory(dir);
            var logPath = Path.Combine(dir, "crash.log");
            File.AppendAllText(logPath, $"[{DateTime.UtcNow:O}] [{source}] {ex}\r\n\r\n");
        }
        catch { }
    }
}
