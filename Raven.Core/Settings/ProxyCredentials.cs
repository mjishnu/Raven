using Windows.Security.Credentials;

namespace Raven.Core.Settings;

// A saved configuration refers to a credential by key, so a replacement password can be
// staged without overwriting the password that the persisted configuration still needs.
internal interface IProxyCredentials
{
    string? Read(string key);
    void Save(string key, string password);
    void Remove(string key);
}

internal sealed class ProxyCredentials : IProxyCredentials
{
    private const string Resource = "Raven proxy";

    public string Read(string key)
    {
        var credential = new PasswordVault().Retrieve(Resource, key);
        credential.RetrievePassword();
        return credential.Password;
    }

    public void Save(string key, string password) =>
        new PasswordVault().Add(new PasswordCredential(Resource, key, password));

    public void Remove(string key)
    {
        var vault = new PasswordVault();
        vault.Remove(vault.Retrieve(Resource, key));
    }
}
