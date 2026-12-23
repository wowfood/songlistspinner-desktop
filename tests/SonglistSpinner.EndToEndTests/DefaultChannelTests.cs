using SonglistSpinner.EndToEndTests.Infrastructure;
using SonglistSpinner.EndToEndTests.Scenarios;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace SonglistSpinner.EndToEndTests;

/// <summary>
/// A saved default channel, which the Dashboard loads by itself at startup. Each test saves its settings and seeds
/// the channel before its own app starts.
/// </summary>
public class DefaultChannelTests
{
    [Fact(Timeout = 180_000)]
    public async Task Given_ALoadedDefault_When_ThePlatformChanges_Then_MarkPlayedTargetsTheNewStreamer()
    {
        EndToEnd.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scenario = await AppScenario.StartAsync(cancellationToken, prepare: async (simulator, profile) =>
        {
            profile.SaveSettings(new { DefaultStreamerName = "same_name" });
            await new ChannelSeed("same_name").WithNowPlaying(SongCatalog.Dreams).ApplyAsync(simulator);
        });
        var youtube = await new ChannelSeed("same_name", "youtube")
            .WithNowPlaying(SongCatalog.TakeOnMe).ApplyAsync(scenario.Simulator);
        var dashboard = scenario.Dashboard;
        await Expect(dashboard.NowPlayingSong).ToHaveTextAsync("Artist: Fleetwood Mac | Title: Dreams");

        await scenario.Settings.OpenAsync();
        await scenario.Settings.Connection.OpenAsync();
        await scenario.Settings.Connection.Platform.SelectOptionAsync("youtube");
        await scenario.Settings.SaveAsync();
        await dashboard.OpenAsync();
        await Expect(dashboard.NowPlayingSong).ToHaveTextAsync("Artist: a-ha | Title: Take On Me");
        await dashboard.MarkNowPlayingPlayedAsync();

        var write = await scenario.Simulator.WaitForFirstRequestAsync(ApiCalls.IsQueueChange, cancellationToken);
        Assert.True(ApiCalls.MarkNowPlayingPlayed(youtube.StreamerId)(write));
        Assert.Equal(204, write.StatusCode);
        Assert.Null(youtube.Channel.NowPlaying);
    }

    [Fact(Timeout = 180_000)]
    public async Task Given_ALoadedDefault_When_ADifferentDefaultIsSaved_Then_TheDashboardLocksToTheNewChannel()
    {
        EndToEnd.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scenario = await AppScenario.StartAsync(cancellationToken, prepare: async (simulator, profile) =>
        {
            profile.SaveSettings(new { DefaultStreamerName = "first_streamer" });
            await new ChannelSeed("first_streamer").WithQueued(SongCatalog.Dreams).ApplyAsync(simulator);
            await new ChannelSeed("next_streamer").WithQueued(SongCatalog.TakeOnMe).ApplyAsync(simulator);
        });
        var dashboard = scenario.Dashboard;
        await dashboard.ExpectWheelLabelsAsync(SongCatalog.Dreams.WheelLabel);

        await scenario.Settings.OpenAsync();
        await scenario.Settings.Connection.OpenAsync();
        await scenario.Settings.Connection.DefaultStreamerName.FillAsync("next_streamer");
        await scenario.Settings.SaveAsync();
        await dashboard.OpenAsync();

        await Expect(dashboard.StreamerLabel).ToHaveTextAsync("Streamer: next_streamer");
        await dashboard.ExpectWheelLabelsAsync(SongCatalog.TakeOnMe.WheelLabel);
        await Expect(dashboard.ChangeButton).ToHaveCountAsync(0);
    }

    [Fact(Timeout = 180_000)]
    public async Task Given_AnotherChannelIsLoaded_When_SetupVerifiesTheSavedDefault_Then_TheDashboardLoadsTheDefault()
    {
        EndToEnd.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scenario = await AppScenario.StartAsync(cancellationToken, prepare: async (simulator, profile) =>
        {
            profile.SaveSettings(new { DefaultStreamerName = "default_streamer", HideChangeOptionWhenDefault = false });
            await new ChannelSeed("default_streamer").WithQueued(SongCatalog.Dreams).ApplyAsync(simulator);
            await new ChannelSeed("other_streamer").WithQueued(SongCatalog.TakeOnMe).ApplyAsync(simulator);
        });
        var dashboard = scenario.Dashboard;
        await Expect(dashboard.StreamerLabel).ToHaveTextAsync("Streamer: default_streamer");
        await dashboard.ChangeChannelAsync();
        await dashboard.LoadChannelAsync("other_streamer");

        await scenario.Settings.OpenAsync();
        await scenario.Setup.OpenFromSettingsAsync();
        // The token comes from the environment, so the wizard only needs the channel.
        await scenario.Setup.EnterTokenAsync("");
        await scenario.Setup.ConnectAsync("default_streamer");
        await Expect(scenario.Setup.StepHeading).ToHaveTextAsync("SonglistSpinner is ready");
        await scenario.Setup.OpenDashboardButton.ClickAsync();

        await Expect(dashboard.StreamerLabel).ToHaveTextAsync("Streamer: default_streamer");
        await dashboard.ExpectWheelLabelsAsync(SongCatalog.Dreams.WheelLabel);
    }

    [Fact(Timeout = 180_000)]
    public async Task Given_TheDashboardIsStillLoading_When_AnOverlayConnects_Then_TheSavedSettingsAndDefaultChannelStillLoad()
    {
        EndToEnd.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var scenario = await AppScenario.StartAsync(cancellationToken, prepare: async (simulator, profile) =>
        {
            profile.SaveSettings(new { DefaultStreamerName = "default_streamer", ColorText = "#123456" });
            await new ChannelSeed("default_streamer").WithQueued(SongCatalog.TakeOnMe).ApplyAsync(simulator);
        });
        var dashboard = scenario.Dashboard;
        await Expect(dashboard.StreamerLabel).ToHaveTextAsync("Streamer: default_streamer");
        // Holds the Dashboard's first script call after a reload, until the test releases it.
        await scenario.Page.AddInitScriptAsync("""
            const add = DOMTokenList.prototype.add;
            DOMTokenList.prototype.add = function (...names) {
                add.apply(this, names);
                if (names[0] === 'spinner-page') return new Promise(resolve => { window.releaseDashboard = resolve; });
            };
            """);
        await scenario.Page.ReloadAsync();
        await scenario.Page.WaitForFunctionAsync("typeof window.releaseDashboard === 'function'");
        // The reload removed the probe installed when the app started.
        await WheelProbe.InstallInAppAsync(scenario.Page);

        // The connection renders the Dashboard again. Blazor WebView sends each render to the page as a RenderBatch
        // message, so once one arrives, a setup that wrongly starts from that render has started.
        await scenario.Page.EvaluateAsync("""
            () => window.chrome.webview.addEventListener('message', event => {
                if (String(event.data).startsWith('__bwv:["RenderBatch"')) window.renderedWhileHeld = true;
            })
            """);
        await using var overlay = await OverlayEventStream.ConnectAsync(scenario.App.OverlayEventsUri, cancellationToken);
        await scenario.Page.WaitForFunctionAsync("window.renderedWhileHeld === true");
        await scenario.Page.EvaluateAsync("() => window.releaseDashboard()");

        await Expect(dashboard.StreamerLabel).ToHaveTextAsync("Streamer: default_streamer");
        await dashboard.ExpectWheelLabelsAsync(SongCatalog.TakeOnMe.WheelLabel);
        Assert.Equal("#123456", await dashboard.ReadThemeVariableAsync("--app-text-color"));
    }

    [Fact(Timeout = 180_000)]
    public async Task Given_ASavedDefaultChannel_When_TheAppStarts_Then_TheDashboardLoadsItOnceWithoutAChangeButton()
    {
        EndToEnd.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var scenario = await AppScenario.StartAsync(cancellationToken, prepare: async (simulator, profile) =>
        {
            profile.SaveSettings(new { DefaultStreamerName = "default_streamer" });
            await new ChannelSeed("default_streamer").WithQueued(SongCatalog.TakeOnMe).ApplyAsync(simulator);
        });

        var dashboard = scenario.Dashboard;
        await Expect(dashboard.StreamerLabel).ToHaveTextAsync("Streamer: default_streamer");
        await Expect(dashboard.Status).ToHaveTextAsync("Loaded 1 songs. Press SPIN!");
        await Expect(dashboard.Health.Channel).ToHaveTextAsync("default_streamer");
        // Changing away from the default is hidden unless the user opts in (HideChangeOptionWhenDefault).
        await Expect(dashboard.ChangeButton).ToHaveCountAsync(0);
        // The realtime connection the load opens fetches the queue a second time; by then a second load would have
        // looked the channel up again.
        await scenario.Simulator.WaitForRequestCountAsync(ApiCalls.FetchQueue("default_streamer"), 2, cancellationToken);
        Assert.Single(scenario.Simulator.RequestsTo(HttpMethod.Get, "/streamers"));
    }

    [Fact(Timeout = 180_000)]
    public async Task Given_ADefaultChannelWithTheChangeOptionKept_When_TheAppStarts_Then_TheChannelCanBeChanged()
    {
        EndToEnd.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var scenario = await AppScenario.StartAsync(cancellationToken, prepare: async (simulator, profile) =>
        {
            profile.SaveSettings(new { DefaultStreamerName = "default_streamer", HideChangeOptionWhenDefault = false });
            await new ChannelSeed("default_streamer").WithQueued(SongCatalog.TakeOnMe).ApplyAsync(simulator);
        });

        var dashboard = scenario.Dashboard;
        await Expect(dashboard.StreamerLabel).ToHaveTextAsync("Streamer: default_streamer");
        await Expect(dashboard.ChangeButton).ToBeVisibleAsync();
        await Expect(dashboard.ChangeButton).ToHaveTextAsync("Change");
    }

    [Fact(Timeout = 180_000)]
    public async Task Given_ASavedYouTubeDefaultChannel_When_TheAppStarts_Then_EveryCallNamesTheYouTubeIdentity()
    {
        EndToEnd.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var scenario = await AppScenario.StartAsync(cancellationToken, prepare: async (simulator, profile) =>
        {
            profile.SaveSettings(new { DefaultStreamerName = "tube_streamer", StreamerPlatform = "youtube" });
            await new ChannelSeed("tube_streamer", "youtube")
                .WithQueued(SongCatalog.TakeOnMe, SongCatalog.Africa)
                .ApplyAsync(simulator);
        });

        var dashboard = scenario.Dashboard;
        await Expect(dashboard.StreamerLabel).ToHaveTextAsync("Streamer: tube_streamer");
        await Expect(dashboard.Status).ToHaveTextAsync("Loaded 2 songs. Press SPIN!");
        var simulator = scenario.Simulator;
        Assert.Equal(200, (await simulator.WaitForFirstRequestAsync(ApiCalls.ResolveStreamer("tube_streamer", "youtube"), cancellationToken)).StatusCode);
        Assert.Equal(200, (await simulator.WaitForFirstRequestAsync(ApiCalls.FetchQueue("tube_streamer", "youtube"), cancellationToken)).StatusCode);
        Assert.Equal(200, (await simulator.WaitForFirstRequestAsync(ApiCalls.FetchPlayHistory("tube_streamer", "youtube"), cancellationToken)).StatusCode);
        Assert.All(simulator.Requests, request => Assert.Equal("youtube", request.Query.GetValueOrDefault("platform")));
    }
}
