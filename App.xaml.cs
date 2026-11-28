using System.IO;
using System.Windows;
namespace SHIMMO.AudioControl;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SHIMMO", "AudioControl");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "crash.log"), $"{DateTime.Now:O}\n{e.Exception}\n\n");
            }
            catch { }
            MessageBox.Show("Произошла ошибка: " + e.Exception.Message + "\nЛог: %LocalAppData%\\SHIMMO\\AudioControl\\crash.log",
                "SHIMMO Audio Control", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };
    }
}
