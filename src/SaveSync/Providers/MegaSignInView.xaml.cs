using Playnite.SDK;
using SaveSync.Common;
using SaveSync.Mega;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SaveSync.Providers
{
    public partial class MegaSignInView : UserControl
    {
        public MegaSignInView()
        {
            InitializeComponent();
        }
    }

    // Public so WPF data binding can reach it; constructed only inside this assembly.
    public sealed class MegaSignInViewModel : ObservableObject
    {
        private static readonly ILogger logger = LogManager.GetLogger();

        private readonly IPlayniteAPI api;
        private readonly MegaAccount account;
        private readonly Func<Exception, string> describe;
        private string email;
        private string twoFactorCode = string.Empty;
        private string status = string.Empty;

        internal MegaSignInViewModel(IPlayniteAPI api, MegaAccount account, Func<Exception, string> describe)
        {
            this.api = api;
            this.account = account;
            this.describe = describe;
            email = account.Email ?? string.Empty;
            SignInCommand = new DelegateCommand(SignIn);
            CancelCommand = new DelegateCommand(() => Close?.Invoke(false));
        }

        public string Email { get => email; set => SetValue(ref email, value); }

        public string TwoFactorCode { get => twoFactorCode; set => SetValue(ref twoFactorCode, value); }

        public string Status { get => status; set => SetValue(ref status, value); }

        public ICommand SignInCommand { get; }

        public ICommand CancelCommand { get; }

        /// <summary>The account signed in to, once signing in worked.</summary>
        internal string SignedInAs { get; private set; }

        /// <summary>Reads the password box: WPF can't bind a password.</summary>
        internal Func<string> ReadPassword { get; set; }

        internal Action<bool> Close { get; set; }

        private void SignIn()
        {
            var address = Email?.Trim() ?? string.Empty;
            var password = ReadPassword?.Invoke() ?? string.Empty;
            var code = TwoFactorCode;
            if (address.Length == 0 || password.Length == 0)
            {
                Status = "Enter your MEGA email and password.";
                return;
            }

            Status = string.Empty;
            var outcome = Ui.Run(api, "Syncer: signing in to MEGA…", true, async cancel =>
            {
                await account.SignInAsync(address, password, code, cancel).ConfigureAwait(false);
                return true;
            });
            if (outcome.Canceled)
            {
                return;
            }

            if (outcome.Error != null)
            {
                // Never log the password or the code: the exceptions don't carry them.
                logger.Warn(outcome.Error, "MEGA sign-in failed.");
                Status = describe(outcome.Error);
                return;
            }

            logger.Info("Signed in to MEGA.");
            SignedInAs = account.Email;
            Close?.Invoke(true);
        }
    }

    internal static class MegaSignInWindow
    {
        /// <summary>Shows the sign-in window. The value is the account, or null if the window was closed without signing in.</summary>
        public static ProgressOutcome<string> Show(IPlayniteAPI api, MegaAccount account, Func<Exception, string> describe)
        {
            var viewModel = new MegaSignInViewModel(api, account, describe);
            var view = new MegaSignInView { DataContext = viewModel };
            viewModel.ReadPassword = () => view.PasswordBox.Password;

            var window = api.Dialogs.CreateWindow(new WindowCreationOptions
            {
                ShowCloseButton = true,
                ShowMaximizeButton = false,
                ShowMinimizeButton = false,
            });
            window.Title = "Syncer: sign in to MEGA";
            window.Width = 480;
            window.SizeToContent = SizeToContent.Height;
            window.ResizeMode = ResizeMode.NoResize;
            window.Owner = api.Dialogs.GetCurrentAppWindow();
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            window.Content = view;
            viewModel.Close = signedIn => window.DialogResult = signedIn;
            window.Loaded += (sender, args) =>
            {
                // Signing in again: the email is filled in, so start at the password.
                if (!string.IsNullOrEmpty(viewModel.Email))
                {
                    view.PasswordBox.Focus();
                }
            };

            try
            {
                window.ShowDialog();
            }
            finally
            {
                view.PasswordBox.Clear();
            }

            var signedInAs = viewModel.SignedInAs;
            return new ProgressOutcome<string>(signedInAs, signedInAs == null, null);
        }
    }
}
