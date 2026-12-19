using System.Security.Cryptography;
using System.Text;
using SkillSync.Daemon.Core.Engine;

namespace SkillSync.Daemon.Desktop;

/// <summary>Windows side of <see cref="GitHubCredentials"/>: DPAPI (current user) for a saved token and <c>gh auth token</c> for the CLI sign-in.</summary>
public static class GitHubCredentialsHost
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SkillDial.GitHubToken.v1");

    public static GitHubCredentials Configure(GitHubCredentials credentials, ICommandRunner runner)
    {
        credentials.Protect = data => ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
        credentials.Unprotect = data => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
        credentials.CliTokenSource = async ct =>
        {
            var (exitCode, output) = await runner.RunAsync("gh", ["auth", "token", "--hostname", "github.com"], null, ct).ConfigureAwait(false);
            return exitCode == 0 ? output.Split('\n', 2)[0].Trim() : null;
        };
        return credentials;
    }
}
