using Playnite.SDK;
using SaveSync.Core;
using System;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace SaveSync.Common
{
    internal sealed class ProgressOutcome<T>
    {
        public ProgressOutcome(T value, bool canceled, Exception error)
        {
            Value = value;
            Canceled = canceled;
            Error = error;
        }

        public T Value { get; }

        public bool Canceled { get; }

        public Exception Error { get; }
    }

    internal static class Ui
    {
        public const string Caption = "Syncer";

        /// <summary>
        /// Runs work on a background thread behind Playnite's progress dialog, which keeps Playnite responsive and
        /// blocks the caller until the work is done. Never throws: check Canceled and Error.
        /// </summary>
        public static ProgressOutcome<T> Run<T>(IPlayniteAPI api, string text, bool cancelable, Func<CancellationToken, Task<T>> work)
        {
            return Run(api, text, cancelable, (cancel, status) => work(cancel));
        }

        /// <summary>
        /// <see cref="Run{T}(IPlayniteAPI, string, bool, Func{CancellationToken, Task{T}})"/> whose work can add a second
        /// line to the dialog, such as how much has been uploaded (null removes it). Callable from any thread.
        /// </summary>
        public static ProgressOutcome<T> Run<T>(IPlayniteAPI api, string text, bool cancelable, Func<CancellationToken, Action<string>, Task<T>> work)
        {
            var value = default(T);
            var result = api.Dialogs.ActivateGlobalProgress(
                (Func<GlobalProgressActionArgs, Task>)(async progress =>
                {
                    Action<string> status = detail => progress.Text = detail == null ? text : text + "\n" + detail;
                    value = await Task.Run(() => work(progress.CancelToken, status)).ConfigureAwait(false);
                }),
                new GlobalProgressOptions(text, cancelable) { IsIndeterminate = true });

            var error = Unwrap(result.Error);
            var canceled = result.Canceled || error is OperationCanceledException;
            return new ProgressOutcome<T>(value, canceled, canceled ? null : error);
        }

        /// <summary>Shows a message with one button per option. Returns the chosen index; closing the dialog picks the last option.</summary>
        public static int Ask(IPlayniteAPI api, string message, MessageBoxImage icon, params string[] options)
        {
            var choices = options.Select((title, i) => new MessageBoxOption(title, i == 0, i == options.Length - 1)).ToList();
            var chosen = api.Dialogs.ShowMessage(message, Caption, icon, choices);
            var index = chosen == null ? -1 : choices.FindIndex(c => ReferenceEquals(c, chosen) || c.Title == chosen.Title);
            return index < 0 ? options.Length - 1 : index;
        }

        /// <summary><see cref="Ask"/> from a background thread (e.g. inside <see cref="Run{T}"/>).</summary>
        public static int AskFromBackground(IPlayniteAPI api, string message, MessageBoxImage icon, params string[] options)
        {
            return api.MainView.UIDispatcher.Invoke(() => Ask(api, message, icon, options));
        }

        /// <summary>
        /// The most useful message from an exception chain. <paramref name="service"/> names what a connection
        /// failure couldn't reach ("Google"); for cloud errors, use the provider's Describe, which passes it.
        /// </summary>
        public static string Describe(Exception error, string service = null)
        {
            while ((error is AggregateException || error is CloudUnavailableException || error is TargetInvocationException) && error.InnerException != null)
            {
                error = error.InnerException;
            }

            if (error is HttpRequestException)
            {
                var reason = error.InnerException?.Message ?? error.Message;
                return service == null ? "Couldn't connect: " + reason : $"Couldn't reach {service}: {reason}";
            }

            return error?.Message ?? "Unknown error.";
        }

        /// <summary>The text with its first letter in capitals, for a name that starts a sentence ("the shared folder").</summary>
        public static string Sentence(string text)
        {
            return string.IsNullOrEmpty(text) ? text : char.ToUpper(text[0], CultureInfo.CurrentCulture) + text.Substring(1);
        }

        public static string Size(long bytes)
        {
            if (bytes < 1024)
            {
                return bytes + " bytes";
            }

            var units = new[] { "KB", "MB", "GB" };
            double value = bytes;
            var unit = -1;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }

            return value.ToString(value < 10 ? "0.0" : "0", CultureInfo.CurrentCulture) + " " + units[unit];
        }

        public static string When(DateTime utc)
        {
            var local = utc.ToLocalTime();
            return local.Date == DateTime.Today ? "today at " + local.ToString("t", CultureInfo.CurrentCulture) : local.ToString("g", CultureInfo.CurrentCulture);
        }

        private static Exception Unwrap(Exception error)
        {
            while (error is AggregateException && error.InnerException != null)
            {
                error = error.InnerException;
            }

            return error;
        }
    }

    internal sealed class DelegateCommand : ICommand
    {
        private readonly Action<object> execute;

        public DelegateCommand(Action execute) : this(_ => execute())
        {
        }

        public DelegateCommand(Action<object> execute)
        {
            this.execute = execute;
        }

        public event EventHandler CanExecuteChanged
        {
            add { CommandManager.RequerySuggested += value; }
            remove { CommandManager.RequerySuggested -= value; }
        }

        public bool CanExecute(object parameter) => true;

        public void Execute(object parameter) => execute(parameter);
    }
}
