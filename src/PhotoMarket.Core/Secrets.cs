using System.Runtime.InteropServices;
using Windows.Security.Credentials;

namespace PhotoMarket.Core;

/// <summary>An error of an external service with text that can be shown to the user.</summary>
public sealed class ServiceException(string message, Exception? inner = null) : Exception(message, inner);

public enum Secret { ClaudeKey, OpenAiKey, GoogleClientId, GoogleClientSecret, GmailToken, GmailAddress, GooglePhotosToken }

/// <summary>Keys and tokens. Reading a missing value returns null, writing null deletes it.</summary>
public interface ISecrets
{
    string? this[Secret secret] { get; set; }
}

/// <summary>Keeps keys in Windows Credential Manager: they are encrypted and do not get into the program's files.</summary>
public sealed class WindowsSecrets : ISecrets
{
    private const string Resource = "PhotoMarket";
    private const int NotFound = unchecked((int)0x80070490);

    private readonly PasswordVault _vault = new();

    public WindowsSecrets()
    {
        // Version 1.0.0 kept a GitHub token for updates here. It is no longer needed.
        if (Find("GitHubToken") is { } unused)
            _vault.Remove(unused);
    }

    public string? this[Secret secret]
    {
        get
        {
            if (Find(secret.ToString()) is not { } credential)
                return null;
            credential.RetrievePassword();
            return credential.Password;
        }
        set
        {
            if (Find(secret.ToString()) is { } old)
                _vault.Remove(old);
            if (!string.IsNullOrEmpty(value))
                _vault.Add(new PasswordCredential(Resource, secret.ToString(), value));
        }
    }

    private PasswordCredential? Find(string name)
    {
        try
        {
            return _vault.Retrieve(Resource, name);
        }
        catch (COMException ex) when (ex.HResult == NotFound)
        {
            return null;
        }
    }
}
