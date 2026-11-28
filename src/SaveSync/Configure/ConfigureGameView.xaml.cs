using Playnite.SDK;
using Playnite.SDK.Models;
using SaveSync.Services;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SaveSync.Configure
{
    public partial class ConfigureGameView : UserControl
    {
        public ConfigureGameView()
        {
            InitializeComponent();
        }
    }

    internal static class ConfigureGameWindow
    {
        /// <summary>Shows the setup window for a game. Returns true if the setup was saved.</summary>
        public static bool Show(IPlayniteAPI api, SyncCoordinator coordinator, Game game)
        {
            var viewModel = new ConfigureGameViewModel(api, coordinator, game, coordinator.Links.Get(SyncCoordinator.GameKey(game)));
            var window = api.Dialogs.CreateWindow(new WindowCreationOptions
            {
                ShowCloseButton = true,
                ShowMaximizeButton = true,
                ShowMinimizeButton = false,
            });

            window.Title = "Save Sync: " + game.Name;
            window.Width = 780;
            window.Height = 640;
            window.Owner = api.Dialogs.GetCurrentAppWindow();
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            window.Content = new ConfigureGameView { DataContext = viewModel };
            viewModel.Close = saved => window.DialogResult = saved;

            // Once the window is up, check whether another PC already set this game up.
            window.Loaded += (sender, args) =>
                window.Dispatcher.BeginInvoke(new Action(viewModel.LoadFromDriveIfAvailable), DispatcherPriority.ApplicationIdle);

            window.ShowDialog();
            return viewModel.Saved;
        }
    }
}
