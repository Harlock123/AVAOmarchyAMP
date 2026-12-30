using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using OmarchyAmp.Audio;
using OmarchyAmp.Avalonia.ViewModels;
using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public sealed class ProblemTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("amp-problems-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>What .NET throws when a certificate isn't trusted.</summary>
    private static HttpRequestException BadCertificate() => new(HttpRequestError.SecureConnectionError,
        "The SSL connection could not be established, see inner exception.",
        new AuthenticationException("The remote certificate is invalid because of errors in the certificate chain: UntrustedRoot"));

    private const string Found = """
        [{"name":"Plain Jazz","url":"http://jazz.local/live","url_resolved":"http://jazz.local/live","tags":"jazz","codec":"MP3","bitrate":128},
         {"name":"Secure Jazz","url":"https://jazz.local/live","url_resolved":"https://jazz.local/live","tags":"jazz"}]
        """;

    /// <summary>A work network: every secure connection fails, plain HTTP gets through.</summary>
    private static FakeHttp WorkNetwork() => new((request, _) => request.RequestUri!.Scheme == "https"
        ? throw BadCertificate()
        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Found, Encoding.UTF8, "application/json") });

    private MainViewModel Player(FakeHttp http, AppSettings? settings = null) => new(new NullPlayer("no sound in tests"),
        settings ?? new AppSettings { DownloadFolder = Path.Combine(_root, "Music") }, Path.Combine(_root, "s.json"), new RadioDirectory(new HttpClient(http)));

    [Fact]
    public void The_cause_is_found_behind_see_inner_exception()
    {
        var p = Problem.From("The search didn't work", new IOException("Can't connect", BadCertificate()));
        Assert.Equal(ProblemKind.Secure, p.Kind);
        Assert.Contains("doesn't trust the certificate", p.Reason);
        Assert.DoesNotContain("inner exception", p.Reason);
        Assert.Contains("UntrustedRoot", p.Details);
        Assert.Contains("SecureConnectionError", p.Details);

        var cut = Problem.From("x", new HttpRequestException(HttpRequestError.SecureConnectionError, "see inner exception", new IOException("reset")));
        Assert.Equal(ProblemKind.Secure, cut.Kind);
        Assert.Contains("cut off", cut.Reason);
    }

    [Fact]
    public void Other_failures_say_what_they_are()
    {
        static (ProblemKind, string) Of(Exception ex) => (Problem.From("x", ex).Kind, Problem.ReasonFor(ex));
        var (kind, reason) = Of(new HttpRequestException(HttpRequestError.NameResolutionError, "Name or service not known", new SocketException((int)SocketError.HostNotFound)));
        Assert.Equal(ProblemKind.Network, kind);
        Assert.Contains("couldn't be found", reason);
        Assert.Contains("refused", Of(new HttpRequestException(HttpRequestError.ConnectionError, "x", new SocketException((int)SocketError.ConnectionRefused))).Item2);
        Assert.Equal((ProblemKind.Refused, "The server said no: 403 Forbidden."),
            Of(new HttpRequestException("Response status code does not indicate success: 403 (Forbidden).", null, HttpStatusCode.Forbidden)));
        // The app's own words are kept.
        Assert.Equal((ProblemKind.Refused, "The server refused the sign-in."), Of(new HttpRequestException("The server refused the sign-in.", null, HttpStatusCode.Unauthorized)));
        Assert.Equal((ProblemKind.Other, "This isn't audio."), Of(new InvalidDataException("This isn't audio.")));
    }

    [Fact]
    public async Task A_search_refused_over_SSL_offers_one_without_it()
    {
        var http = WorkNetwork();
        using var vm = Player(http);
        var problems = new List<Problem>();
        vm.ProblemRaised += problems.Add;
        vm.Radio.Filter = "jazz";
        await vm.Radio.SearchOnlineCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(problems).CanSearchWithoutSsl);
        Assert.Contains("certificate", vm.Radio.Message);
        // It never goes without SSL by itself.
        Assert.False(vm.Radio.WithoutSsl);
        Assert.All(http.Requests, r => Assert.Equal("https", r.Request.RequestUri!.Scheme));

        http.Requests.Clear();
        vm.Radio.SearchWithoutSsl();
        await (vm.Radio.SearchOnlineCommand.ExecutionTask ?? Task.CompletedTask);
        Assert.Equal("Plain Jazz", Assert.Single(vm.Radio.Stations).Name); // cliamp's and the secure one need SSL
        var asked = Assert.Single(http.Requests).Request.RequestUri!;
        Assert.Equal("http", asked.Scheme);
        Assert.Contains("is_https=false", asked.Query);
        Assert.Single(problems);

        vm.SaveSettings();
        Assert.True(AppSettings.Load(Path.Combine(_root, "s.json")).RadioWithoutSsl);
    }

    [Fact]
    public async Task Without_SSL_nothing_secure_is_asked_for_until_its_turned_off()
    {
        var http = WorkNetwork();
        using var vm = Player(http, new AppSettings { RadioWithoutSsl = true, DownloadFolder = Path.Combine(_root, "Music"),
            MyStations = [new RadioStation("Mine", "http://mine.local/live"), new RadioStation("Mine, secure", "https://mine.local/live")] });
        await vm.LoadStationsAsync();
        Assert.Empty(http.Requests);
        Assert.Equal(["Mine"], vm.Radio.Stations.Select(s => s.Name));
        Assert.Equal(2, vm.Radio.MyStations.Count); // hidden, not lost

        vm.Radio.WithoutSsl = false;
        Assert.Contains(vm.Radio.Stations, s => s.Name == "Lofi");
        Assert.Contains(vm.Radio.Stations, s => s.Name == "Mine, secure");
        Assert.Contains(http.Requests, r => r.Request.RequestUri!.ToString() == RadioDirectory.CliampStationsUrl);
    }

    [Fact]
    public async Task A_block_page_in_place_of_the_directory_is_an_error_not_a_crash()
    {
        using var vm = Player(new FakeHttp((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Blocked by policy</html>", Encoding.UTF8, "text/html") }));
        Problem? problem = null;
        vm.ProblemRaised += p => problem = p;
        vm.Radio.Filter = "jazz";
        await vm.Radio.SearchOnlineCommand.ExecuteAsync(null);
        Assert.Contains("blocked", problem!.Reason);
        Assert.False(problem.CanSearchWithoutSsl);
    }
}
