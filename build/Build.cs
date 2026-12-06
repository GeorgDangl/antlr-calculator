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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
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
    [AzureKeyVaultSecret] string GitHubAuthenticationToken;
    [AzureKeyVaultSecret] readonly string DanglCiCdTeamsWebhookUrl;
    [AzureKeyVaultSecret("NpmDanglJenkinsAccessToken")] readonly string NpmAccessToken;
    [Parameter("Azure Storage account hosting the demo website")] readonly string DemoStorageAccount = "antlrcalculatordemo";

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
        .Requires(() => NpmAccessToken)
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

            PublishNpmPackage(distDirectory, NpmAccessToken, npmTag);

            if (npmTag == "latest")
            {
                SendTeamsMessage("New Release", $"New release available for antlr-calculator: {version.NuGetVersion}", false);
            }

        });

    static void PublishNpmPackage(AbsolutePath packageDirectory, string accessToken, string tag)
    {
        var npmrcPath = packageDirectory / ".npmrc";
        try
        {
            npmrcPath.WriteAllText($"registry=https://registry.npmjs.org/\n//registry.npmjs.org/:_authToken={accessToken}\n");
            Npm($"publish --access public --tag={tag}", packageDirectory);
        }
        finally
        {
            npmrcPath.DeleteFile();
        }
    }

    Target DeployDemo => _ => _
        .DependsOn(Clean)
        .OnlyWhenStatic(() => !IsJenkinsPullRequest)
        .Executes(async () =>
        {
            if (string.IsNullOrWhiteSpace(DemoStorageAccount) || !Regex.IsMatch(DemoStorageAccount, @"\A[a-z0-9]{3,24}\z"))
            {
                throw new InvalidOperationException("Pass --DemoStorageAccount with the target Azure Storage account name.");
            }
            DanglCiCdSlackWebhookUrl.NotNullOrWhiteSpace();

            var version = GetVersion();
            Npm("ci", RootDirectory);
            Npm("run build", RootDirectory);
            var demoDirectory = OutputDirectory / "demo";
            (RootDirectory / "demo").Copy(demoDirectory);
            var indexFile = demoDirectory / "index.html";
            File.WriteAllText(indexFile, File.ReadAllText(indexFile).Replace("@@APP_VERSION@@", version.NuGetVersion));

            using var httpClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            var accessToken = await GetStorageAccessToken(httpClient, KeyVaultTenantId, KeyVaultClientId, KeyVaultClientSecret);
            await DeployDemoToStorage(httpClient, demoDirectory, DemoStorageAccount, accessToken);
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
        });

    static async Task<string> GetStorageAccessToken(HttpClient httpClient, string tenant, string clientId, string clientSecret)
    {
        if (!Guid.TryParse(tenant, out var tenantId) ||
            string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            throw new InvalidOperationException("Configure KeyVaultTenantId, KeyVaultClientId and KeyVaultClientSecret for Azure Storage authentication.");
        }

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["scope"] = "https://storage.azure.com/.default",
            ["grant_type"] = "client_credentials"
        });
        using var response = await httpClient.PostAsync($"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token", content);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Microsoft Entra token request failed with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        }

        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        if (body.RootElement.ValueKind != JsonValueKind.Object ||
            !body.RootElement.TryGetProperty("access_token", out var token) ||
            token.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(token.GetString()))
        {
            throw new InvalidOperationException("Microsoft Entra did not return an Azure Storage access token.");
        }
        return token.GetString();
    }

    static async Task DeployDemoToStorage(HttpClient httpClient, string demoDirectory, string storageAccount, string accessToken)
    {
        var destination = $"https://{storageAccount}.blob.core.windows.net/$web";
        Log.Information("Deploying the demo to {Destination}", destination);
        var indexFile = Path.Combine(demoDirectory, "index.html");
        // Publish the entry page only after all of its assets have been uploaded.
        foreach (var file in Directory.EnumerateFiles(demoDirectory, "*", SearchOption.AllDirectories)
            .Where(file => file != indexFile).Append(indexFile))
        {
            var blobName = Path.GetRelativePath(demoDirectory, file).Replace(Path.DirectorySeparatorChar, '/');
            var blobPath = string.Join("/", blobName.Split('/').Select(Uri.EscapeDataString));
            using var request = new HttpRequestMessage(HttpMethod.Put, $"{destination}/{blobPath}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Add("x-ms-version", "2021-08-06");
            request.Headers.Add("x-ms-date", DateTimeOffset.UtcNow.ToString("R"));
            request.Headers.Add("x-ms-blob-type", "BlockBlob");
            request.Content = new StreamContent(File.OpenRead(file));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(Path.GetExtension(file).ToLowerInvariant() switch
            {
                ".html" => "text/html",
                ".css" => "text/css",
                ".js" => "text/javascript",
                ".json" or ".map" => "application/json",
                ".txt" or ".ts" => "text/plain",
                ".svg" => "image/svg+xml",
                ".png" => "image/png",
                ".jpg" => "image/jpeg",
                ".gif" => "image/gif",
                ".woff" => "font/woff",
                ".woff2" => "font/woff2",
                ".ttf" => "font/ttf",
                ".otf" => "font/otf",
                ".eot" => "application/vnd.ms-fontobject",
                _ => "application/octet-stream"
            });

            using var response = await httpClient.SendAsync(request);
            if (response.StatusCode != HttpStatusCode.Created)
            {
                response.Headers.TryGetValues("x-ms-error-code", out var errorCodes);
                var errorCode = errorCodes?.FirstOrDefault();
                throw new HttpRequestException($"Blob upload failed for '{blobName}': HTTP {(int)response.StatusCode} {errorCode}.", null, response.StatusCode);
            }
        }
    }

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
