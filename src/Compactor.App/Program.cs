namespace Compactor.App;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // Build helper: TheCompactor.exe --write-icon app.ico
        if (args.Length == 2 && args[0] == "--write-icon")
        {
            using var fs = File.Create(args[1]);
            Theme.WriteIco(fs, 16, 20, 24, 32, 40, 48, 64, 256);
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.SetColorMode(SystemColorMode.Dark);
        Application.Run(new MainForm(args));
    }
}
