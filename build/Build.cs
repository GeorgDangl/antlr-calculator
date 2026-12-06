using Fallout.Common;
using Fallout.Common.CI.Jenkins;
using Fallout.Common.Execution;
using Fallout.Common.Git;
using Fallout.Common.IO;
using Fallout.Common.Tooling;
using Fallout.Common.Tools.AzureKeyVault;
using Fallout.Common.Tools.GitVersion;
using Fallout.Common.Tools.Slack;
using Fallout.Common.Tools.Teams;
using Fallout.GitHub;
using Serilog;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using static Fallout.Common.ChangeLog.ChangelogTasks;
using static Fallout.Common.Tools.Npm.NpmTasks;
using static Fallout.Common.Tools.Slack.SlackTasks;
using static Fallout.GitHub.GitHubTasks;

[UnsetVisualStudioEnvironmentVariables]
class Build : FalloutBuild
{
    public static int Main() => Execute<Build>(x => x.Clean);

    [GitRepository] readonly GitRepository GitRepository;

    AbsolutePath ChangeLogFile => RootDirectory / "CHANGELOG.md";
    AbsolutePath OutputDirectory => RootDirectory / "output";

    [AzureKeyVaultConfiguration(
        BaseUrlParameterName = nameof(KeyVaultBaseUrl),
        ClientIdParameterName = nameof(KeyVaultClientId),
        ClientSecretParameterName = nameof(KeyVaultClientSecret),
        TenantIdParameterName = nameof(KeyVaultTenantId))]
    readonly AzureKeyVaultConfiguration KeyVaultSettings;
    [Parameter] string KeyVaultBaseUrl;
    [Parameter] string KeyVaultClientId;
    [Parameter] string KeyVaultClientSecret;
    [Parameter] string KeyVaultTenantId;
    [AzureKeyVault] AzureKeyVault KeyVault;

    [AzureKeyVaultSecret] string DanglCiCdSlackWebhookUrl;
    [AzureKeyVaultSecret("AntlrCalculatorDemo-WebDeployUsername")] string WebDeployUsername;
    [AzureKeyVaultSecret("AntlrCalculatorDemo-WebDeployPassword")] string WebDeployPassword;
    [AzureKeyVaultSecret] string GitHubAuthenticationToken;
    [AzureKeyVaultSecret] readonly string DanglCiCdTeamsWebhookUrl;
    [Parameter] string AppServiceName = "antlr-calculator-demo";

    bool IsJenkinsPullRequest => !string.IsNullOrEmpty(Jenkins.Instance?.ChangeId);

    static bool IsMaster(string branch) => branch is "master" or "origin/master";

    static GitVersion GetVersion() => GitVersionTasks.GitVersion(s => s
        .SetFramework("net6.0")
        .EnableNoCache()
        .DisableProcessOutputLogging()).Result;

    protected override void OnTargetFailed(string target)
    {
        if (IsServerBuild)
        {
            SendTeamsMessage("Build Failed", $"Target {target} failed for antlr-calculator, " +
                        $"Branch: {GitRepository.Branch}", true);
        }
    }

    void SendTeamsMessage(string title, string message, bool isError)
    {
        if (!string.IsNullOrWhiteSpace(DanglCiCdTeamsWebhookUrl))
        {
            var themeColor = isError ? "f44336" : "00acc1";
            TeamsTasks
                .SendTeamsMessage(m => m
                    .SetTitle(title)
                    .SetText(message)
                    .SetThemeColor(themeColor),
                    DanglCiCdTeamsWebhookUrl);
        }
    }

    Target Clean => _ => _
        .Executes(() =>
        {
            (RootDirectory / "dist").DeleteDirectory();
            (RootDirectory / "demo" / "dist").DeleteDirectory();
            (RootDirectory / "coverage").DeleteDirectory();
            (RootDirectory / "karma-results.xml").DeleteFile();
            OutputDirectory.CreateOrCleanDirectory();
        });

    Target Test => _ => _
        .DependsOn(Clean)
        .Executes(() =>
        {
            Npm("ci", RootDirectory);
            Npm("run test:ci", RootDirectory);
        });

    Target Publish => _ => _
        .DependsOn(Clean)
        .OnlyWhenStatic(() => !IsJenkinsPullRequest)
        .Executes(() =>
        {
            var version = GetVersion();
            Npm("ci", RootDirectory);
            Npm("run build", RootDirectory);
            var distDirectory = RootDirectory / "dist";
            (RootDirectory / "demo" / "dist").Copy(distDirectory);
            File.Copy(RootDirectory / "README.md", distDirectory / "README.md");
            File.Copy(RootDirectory / "LICENSE.md", distDirectory / "LICENSE.md");
            File.Copy(RootDirectory / "CHANGELOG.md", distDirectory / "CHANGELOG.md");
            File.Copy(RootDirectory / "package.json", distDirectory / "package.json");
            Npm($"version {version.NuGetVersion}", distDirectory);

            var npmTag = IsMaster(version.BranchName) ? "latest" : "next";

            Npm($"publish --tag={npmTag}", distDirectory);

            if (npmTag == "latest")
            {
                SendTeamsMessage("New Release", $"New release available for antlr-calculator: {version.NuGetVersion}", false);
            }

        });

    Target DeployDemo => _ => _
        .DependsOn(Clean)
        .OnlyWhenStatic(() => !IsJenkinsPullRequest)
        .Executes(async () =>
        {
            WebDeployUsername.NotNullOrWhiteSpace();
            WebDeployPassword.NotNullOrWhiteSpace();
            AppServiceName.NotNullOrWhiteSpace();
            DanglCiCdSlackWebhookUrl.NotNullOrWhiteSpace();

            var version = GetVersion();
            Npm("ci", RootDirectory);
            Npm("run build", RootDirectory);
            File.WriteAllText(RootDirectory / "demo" / "index.html", File.ReadAllText(RootDirectory / "demo" / "index.html")
                .Replace("@@APP_VERSION@@", version.NuGetVersion));

            var base64Auth = Convert.ToBase64String(Encoding.Default.GetBytes($"{WebDeployUsername}:{WebDeployPassword}"));
            ZipFile.CreateFromDirectory(RootDirectory / "demo", OutputDirectory / "deployment.zip");
            using (var memStream = new MemoryStream(File.ReadAllBytes(OutputDirectory / "deployment.zip")))
            {
                memStream.Position = 0;
                var content = new StreamContent(memStream);
                var httpClient = new HttpClient();
                httpClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", base64Auth);
                var requestUrl = $"https://{AppServiceName}.scm.azurewebsites.net/api/zipdeploy";
                var response = await httpClient.PostAsync(requestUrl, content);
                var responseString = await response.Content.ReadAsStringAsync();
                Log.Information("{DeploymentResponse}", responseString);
                response.EnsureSuccessStatusCode();
                Log.Information("Deployment finished");

                await SendSlackMessageAsync(c => c
                    .SetUsername("Dangl CI Build")
                    .SetAttachments(new SlackMessageAttachment()
                        .SetText("A new version was deployed for antlr-calculator")
                        .SetColor("good")
                        .SetFields(new[]
                        {
                                        new SlackMessageField()
                                            .SetTitle("Version")
                                            .SetValue(version.NuGetVersion)
                        })),
                    DanglCiCdSlackWebhookUrl);
            }
        });

    Target PublishGitHubRelease => _ => _
        .OnlyWhenStatic(() => !IsJenkinsPullRequest && IsMaster(Jenkins.Instance?.BranchName ?? GitRepository.Branch))
        .Executes(async () =>
        {
            GitHubAuthenticationToken.NotNullOrWhiteSpace();
            var version = GetVersion();
            var releaseTag = $"v{version.MajorMinorPatch}";

            var changeLogSectionEntries = ExtractChangelogSectionNotes(ChangeLogFile);
            var latestChangeLog = changeLogSectionEntries
                .Aggregate((c, n) => c + Environment.NewLine + n);
            var completeChangeLog = $"## {releaseTag}" + Environment.NewLine + latestChangeLog;

            var repositoryInfo = GetGitHubRepositoryInfo(GitRepository);

            await PublishRelease(x => x
                    .SetCommitSha(version.Sha)
                    .SetReleaseNotes(completeChangeLog)
                    .SetRepositoryName(repositoryInfo.repositoryName)
                    .SetRepositoryOwner(repositoryInfo.gitHubOwner)
                    .SetTag(releaseTag)
                    .SetToken(GitHubAuthenticationToken));
        });
}
