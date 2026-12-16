using ThixSync.Core.Models;
using ThixSync.Core.Storage;
using ThixSync.Core.Storage.Providers.Box;
using ThixSync.Core.Storage.Providers.Dropbox;
using ThixSync.Core.Storage.Providers.GoogleDrive;
using ThixSync.Core.Storage.Providers.OAuth;
using ThixSync.Core.Storage.Providers.OneDrive;

namespace ThixSync.Core.Business;

/// <summary>
/// The sign-in itself: the app registration of the type (own one from Einstellungen › Erweitert, else the built-in one), the browser with
/// PKCE and a loopback address (<see cref="OAuthFlow"/>), the refresh token kept as the secret of the connection (<see cref="OAuthSecret"/>,
/// protected, never synced) and the account as "Angemeldet als".
/// </summary>
public static partial class OAuthService
{
    public static partial bool IsConfigured(ConnectionKind kind) => OAuthApp.Find(kind) is not null;

    public static async partial Task<string> SignInAsync(Guid connectionId, CancellationToken cancellationToken)
    {
        var connection = ConnectionService.Find(connectionId)
            ?? throw new BusinessException(T("Bitte die Verbindung zuerst speichern, dann anmelden.", "Please save the connection first, then sign in."));
        var type = ConnectionCatalog.Get(connection.Kind);
        if (type.Auth != AuthKind.OAuth)
        {
            throw new BusinessException(F("{0} meldet sich nicht im Browser an.", "{0} does not sign in in the browser.", type.Name));
        }

        AccessPolicy.EnsureConnectionKindAllowed(connection.Kind);
        var app = OAuthApp.Find(connection.Kind) ?? throw new BusinessException(OAuthApp.NotConfiguredMessage(connection.Kind));

        var tokens = await OAuthFlow.SignInAsync(app, OpenBrowser, cancellationToken);
        if (tokens.RefreshToken is not { Length: > 0 } refreshToken)
        {
            throw new BusinessException(F("{0} hat keinen dauerhaften Zugang erteilt – bitte erneut anmelden und den Zugriff erlauben.", "{0} did not grant lasting access – please sign in again and allow the access.", app.ProviderName));
        }

        string account;
        try
        {
            account = connection.Kind == ConnectionKind.Microsoft365Mail
                ? tokens.AccountFromIdToken() is { Length: > 0 } named ? named : throw new StorageException(StorageErrorKind.Authentication, T("Microsoft nennt das Konto nicht.", "Microsoft does not name the account."))
                : await ReadAccountAsync(connection.Kind, tokens.AccessToken, cancellationToken);
        }
        catch (StorageException exception)
        {
            throw new BusinessException(F("Angemeldet, aber das Konto ließ sich nicht lesen: {0}", "Signed in, but the account could not be read: {0}", exception.Message));
        }

        if (connection.Kind == ConnectionKind.Microsoft365Mail)
        {
            Storage.Providers.Mail.MailCache.Forget(connectionId); // another mailbox, maybe: its names are read anew
        }

        ConnectionService.SaveSecret(connectionId, new OAuthSecret(refreshToken, app.ClientId, account).ToJson());
        OAuthTokenSource.Forget(connectionId);
        ConnectionService.SaveLearnedSetting(connectionId, ConnectionFields.SignedInAs, account);
        return account;
    }

    private static Task<string> ReadAccountAsync(ConnectionKind kind, string accessToken, CancellationToken cancellationToken)
    {
        var api = new CloudApi(ConnectionCatalog.Get(kind).Name, OAuthTokenSource.Fixed(accessToken), 1, (_, _) => default);
        return kind switch
        {
            ConnectionKind.GoogleDrive => GoogleDriveStorage.ReadAccountAsync(api, cancellationToken),
            ConnectionKind.OneDrive or ConnectionKind.SharePoint => GraphStorage.ReadAccountAsync(api, cancellationToken),
            ConnectionKind.Dropbox => DropboxStorage.ReadAccountAsync(api, cancellationToken),
            ConnectionKind.Box => BoxStorage.ReadAccountAsync(api, cancellationToken),
            _ => throw new BusinessException(F("{0} meldet sich nicht im Browser an.", "{0} does not sign in in the browser.", ConnectionCatalog.Get(kind).Name)),
        };
    }
}
