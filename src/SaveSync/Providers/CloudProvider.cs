using Playnite.SDK;
using SaveSync.Common;
using SaveSync.Core.Cloud;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Providers
{
    /// <summary>
    /// A cloud service Syncer can keep saves in: its sign-in, its store, and the words its messages use for it.
    /// The sync engine only sees <see cref="Store"/>; the rest is for Syncer's dialogs and settings.
    /// </summary>
    internal abstract class CloudProvider
    {
        /// <summary>Saved in the settings to say which provider this PC uses. Never change it once released.</summary>
        public abstract string Id { get; }

        /// <summary>Where the saves are, as messages say it: "in Google Drive", "from Google Drive".</summary>
        public abstract string Name { get; }

        /// <summary>What you sign in to and connect to, as messages say it: "signed in to Google", "couldn't reach Google".</summary>
        public abstract string ServiceName { get; }

        /// <summary>
        /// What signing in involves, following "Sign in now?": "Your browser opens for it". No full stop, so messages
        /// can go on with ", and the game starts afterwards".
        /// </summary>
        public abstract string SignInHow { get; }

        /// <summary>Why a sign-in can be missing; shown in the sign-in dialogs.</summary>
        public abstract string SignInReasons { get; }

        /// <summary>A line under the account in the settings, such as a setup problem; null for none.</summary>
        public virtual string SetupStatus => null;

        // ---- Wording ----------------------------------------------------------------------------------------------
        // The defaults suit a service you sign in to. A provider without an account (a shared folder) overrides them.

        /// <summary>How the settings' list of services names it.</summary>
        public virtual string DisplayName => Name;

        /// <summary>"Syncer isn't signed in to Google": starts a sentence, with no full stop.</summary>
        public virtual string NotSignedIn => $"Syncer isn't signed in to {ServiceName}";

        /// <summary>Asks to sign in, before <see cref="SignInHow"/>: "Sign in now?".</summary>
        public virtual string SignInPrompt => "Sign in now?";

        /// <summary>The dialogs' button that signs in.</summary>
        public virtual string SignInButton => "Sign in now";

        /// <summary>Follows "Click here to": "sign in".</summary>
        public virtual string SignInVerb => "sign in";

        public virtual string AccountHeading => $"{ServiceName} account";

        /// <summary>The settings' sign-in button.</summary>
        public virtual string SignInLabel => $"Sign in to {ServiceName}…";

        public virtual string SignOutLabel => "Sign out";

        public virtual string SignOutQuestion =>
            $"Sign out of {ServiceName} on this PC?\n\nSaves stop syncing on this PC until you sign in again. Nothing is deleted.";

        /// <summary>The settings' account line with no sign-in.</summary>
        public virtual string NotSignedInStatus => "Not signed in.";

        /// <summary>The settings' account line for a sign-in that works.</summary>
        public virtual string SignedInStatus(string account) => $"Signed in as {account}.";

        /// <summary>The settings' account line when the account couldn't be checked.</summary>
        public virtual string UncheckedStatus(string problem) => "Signed in, but the account couldn't be checked: " + problem;

        public virtual string FolderHeading => $"{Ui.Sentence(Name)} folder";

        public virtual string FolderHint => $"Saves are stored in this folder in {Name}. Use the same name on every PC.";

        /// <summary>
        /// Where this PC's sync state for this provider is kept, relative to Syncer's data folder. Each provider has
        /// its own: a revision in one cloud means nothing in another.
        /// </summary>
        public virtual string LocalStateFolder => Path.Combine("providers", Id, "state");

        /// <summary>True if this PC has a saved sign-in. It may still have expired or been removed.</summary>
        public abstract bool HasStoredSignIn { get; }

        /// <summary>The store the sync engine uses, for the cloud folder named in the settings.</summary>
        public abstract ICloudStore Store { get; }

        /// <summary>
        /// Signs in, showing whatever that takes (a progress dialog, a window). Call it on the UI thread.
        /// The value is the account, as <see cref="GetAccountAsync"/> describes it.
        /// </summary>
        public abstract ProgressOutcome<string> SignIn(IPlayniteAPI api);

        /// <summary>The signed-in account as the settings show it, for example "Name &lt;email&gt;".</summary>
        public abstract Task<string> GetAccountAsync(CancellationToken cancel);

        /// <summary>
        /// Signs out on this PC, and at the service where it can. Returns a problem for the user if the service
        /// couldn't be told, or null.
        /// </summary>
        public abstract Task<string> SignOutAsync(CancellationToken cancel);

        /// <summary>True if the error, anywhere in its chain, means "sign in again".</summary>
        public bool IsSignInProblem(Exception error)
        {
            for (var current = error; current != null; current = current.InnerException)
            {
                if (IsSignInRequired(current))
                {
                    return true;
                }

                if (current is AggregateException aggregate && aggregate.InnerExceptions.Any(IsSignInProblem))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>The most useful message for an error from this provider's store or sign-in.</summary>
        public virtual string Describe(Exception error) => Ui.Describe(error, ServiceName);

        /// <summary>True if this exception itself (not the ones inside it) means "sign in again".</summary>
        protected abstract bool IsSignInRequired(Exception error);
    }

    /// <summary>The providers this build supports. The settings pick one by its <see cref="CloudProvider.Id"/>.</summary>
    internal sealed class CloudProviders
    {
        private static readonly ILogger logger = LogManager.GetLogger();

        private readonly IReadOnlyList<CloudProvider> all;
        private string reportedUnknownId;

        /// <summary>The first provider is the default.</summary>
        public CloudProviders(params CloudProvider[] providers)
        {
            if (providers.Length == 0)
            {
                throw new ArgumentException("At least one provider is needed.", nameof(providers));
            }

            all = providers;
        }

        public IReadOnlyList<CloudProvider> All => all;

        /// <summary>The provider with this ID, or the default one if the ID is empty or unknown.</summary>
        public CloudProvider Get(string id)
        {
            var found = all.FirstOrDefault(p => p.Id == id);
            if (found != null)
            {
                return found;
            }

            if (!string.IsNullOrEmpty(id) && id != reportedUnknownId)
            {
                // A setting from a newer version, say. Log it once rather than on every call.
                reportedUnknownId = id;
                logger.Warn($"The settings name an unknown cloud provider '{id}'; using {all[0].Name}.");
            }

            return all[0];
        }
    }
}
