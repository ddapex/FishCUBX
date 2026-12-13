using System;
using System.Threading;
using System.Windows.Forms;

namespace CubixFishBot;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        // Два экземпляра конфликтуют за глобальные хоткеи F6-F10:
        // второй не получает клавиши, и кажется, что бот «не реагирует».
        using var mutex = new Mutex(true, "CubixFishBot_SingleInstance", out bool created);
        if (!created)
        {
            MessageBox.Show("CubixFish Bot уже запущен.\nЗакрой лишний экземпляр и попробуй снова.",
                "CubixFish", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}
