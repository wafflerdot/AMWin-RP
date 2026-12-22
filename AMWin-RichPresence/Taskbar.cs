using System;
using System.Windows;

namespace AMWin_RichPresence {
    public partial class Taskbar {

        private SettingsWindow? settingsWindow;

        private void SettingsWindow_Closed(object? sender, EventArgs e) {
            if (settingsWindow != null) {
                settingsWindow.Closed -= SettingsWindow_Closed;
                settingsWindow = null;
            }
        }

        private void ShowWindow() {
            if (settingsWindow == null) {
                settingsWindow = new SettingsWindow();
                settingsWindow.Closed += SettingsWindow_Closed;
                settingsWindow.Show();
            } else {
                if (settingsWindow.WindowState == WindowState.Minimized) {
                    settingsWindow.WindowState = WindowState.Normal;
                }
                settingsWindow.Show();
            }
            settingsWindow.Activate();
            settingsWindow.Focus();
        }

        internal void TaskbarIcon_DoubleClick(object sender, RoutedEventArgs e) {
            ShowWindow();
        }

        internal void MenuItemSettings_Click(object sender, RoutedEventArgs e) {
            ShowWindow();
        }

        internal void MenuItemExit_Click(object sender, RoutedEventArgs e) {
            Application.Current.Shutdown();
        }
    }
}
