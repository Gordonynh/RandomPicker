using Avalonia.Controls;
using ClassIsland.RandomPicker.Services;
using ClassIsland.RandomPicker.Views;

namespace ClassIsland.RandomPicker.Standalone;

/// <summary>
/// 设置窗口。插件版的设置页挂在「ClassIsland 应用设置 → 随机抽选」里，
/// 独立版没有那个宿主窗口，就自己开一个，里面放同一份 <see cref="PickerSettingsPage"/>。
/// </summary>
public class SettingsWindow : Window
{
    public SettingsWindow(PickerHostService host)
    {
        Title = "随机抽选 · 设置";
        Icon = App.LoadIcon();
        Width = 780;
        Height = 700;
        MinWidth = 520;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Content = new PickerSettingsPage(host);
    }
}
