using System.Runtime.InteropServices;
using Rokat.PortableUpdate;

namespace Rokat.Launcher;

/// <summary>Starts the version selected by the portable installation's durable state.</summary>
internal static partial class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            if (args is ["--release-key-ids"])
            {
                foreach (var id in PortableUpdateEnvironment.GetReleaseKeyIds(typeof(Program).Assembly)) Console.WriteLine(id);
                return 0;
            }
            var message = PortableLauncher.Run(AppContext.BaseDirectory, args);
            if (message is not null) ShowMessage(message);
            return message is null ? 0 : 1;
        }
        catch (Exception error)
        {
            PortableLauncher.LogFailure(AppContext.BaseDirectory, error);
            ShowMessage(error.Message);
            return 1;
        }
    }

    private static void ShowMessage(string message)
    {
        if (!OperatingSystem.IsWindows()) return;
        var instruction = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru"
            ? "Не удалось запустить Rokat. Закройте другие экземпляры. Для восстановления из локальной копии используйте Rokat.exe --restore-previous с прежним каталогом данных. Если копия недоступна, распакуйте проверенный архив в новую папку. Сохраните исходную папку."
            : "Rokat could not start. Close other instances. To recover the local backup, run Rokat.exe --restore-previous with the original data directory. If no backup is available, extract a verified archive to a new folder. Keep the original folder.";
        _ = MessageBox(0, instruction + Environment.NewLine + message, "Rokat", 0x10);
    }

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint window, string text, string caption, uint type);
}
