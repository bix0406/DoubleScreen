using System;
using System.ServiceProcess;
using DoubleScreen.Helper;

namespace DoubleScreen
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            switch (args.Length > 0 ? args[0] : "")
            {
                // The helper's roles; the app itself never needs more than normal rights.
                case "--service":
                    Log.FilePath = HelperInstaller.LogFile;
                    ServiceBase.Run(new HelperService());
                    return 0;
                case "--input-helper":
                    Log.FilePath = HelperInstaller.LogFile;
                    return HelperService.RunHelper(args);
                case "--install-helper": return HelperInstaller.Execute(true);
                case "--remove-helper": return HelperInstaller.Execute(false);
            }
            var app = new App();
            app.InitializeComponent();
            return app.Run();
        }
    }
}
