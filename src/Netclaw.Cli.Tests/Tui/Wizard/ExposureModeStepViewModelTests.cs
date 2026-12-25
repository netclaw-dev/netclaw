// -----------------------------------------------------------------------
// <copyright file="ExposureModeStepViewModelTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Cli.Tui.Wizard;
using Netclaw.Cli.Tui.Wizard.Steps;
using Netclaw.Configuration;
using Netclaw.Providers;
using Xunit;

namespace Netclaw.Cli.Tests.Tui.Wizard;

public sealed class ExposureModeStepViewModelTests : WizardStepTestBase
{
    [Fact]
    public void Prefill_from_unparseable_exposure_mode_falls_back_to_local_without_throwing()
    {
        // A migrated/hand-edited config with an unsupported ExposureMode must not crash wizard
        // prefill; it degrades to the most restrictive Local (local-only) default.
        using var context = new WizardContext
        {
            Paths = Context.Paths,
            Registry = new ProviderDescriptorRegistry([]),
            RequestRedraw = () => { },
            ExistingConfig = new Dictionary<string, object>
            {
                ["Daemon"] = new Dictionary<string, object> { ["ExposureMode"] = "WormHole" },
            },
        };
        using var step = new ExposureModeStepViewModel();

        step.OnEnter(context, NavigationDirection.Forward);

        Assert.Equal(ExposureMode.Local, step.SelectedMode);
    }

    // ── Sub-step navigation ───────────────────────────────────────────────────

    [Fact]
    public void TryAdvance_LocalMode_ReturnsFalse()
    {
        using var step = new ExposureModeStepViewModel();
        step.OnEnter(Context, NavigationDirection.Forward);
        step.SelectedMode = ExposureMode.Local;

        Assert.False(step.TryAdvance()); // step complete
    }

    [Theory]
    [InlineData(ExposureMode.TailscaleServe)]
    [InlineData(ExposureMode.TailscaleFunnel)]
    [InlineData(ExposureMode.CloudflareTunnel)]
    public void TryAdvance_NonLocal_AdvancesToConfirmation(ExposureMode mode)
    {
        using var step = new ExposureModeStepViewModel();
        step.OnEnter(Context, NavigationDirection.Forward);
        step.SelectedMode = mode;

        var result = step.TryAdvance();

        Assert.True(result);
        Assert.Equal(1, step.CurrentSubStep);
    }

    [Fact]
    public void TryAdvance_NonLocal_FromConfirmation_ReturnsFalse()
    {
        using var step = new ExposureModeStepViewModel();
        step.OnEnter(Context, NavigationDirection.Forward);
        step.SelectedMode = ExposureMode.TailscaleFunnel;
        step.TryAdvance(); // → confirmation

        Assert.False(step.TryAdvance()); // step complete
    }

    [Fact]
    public void TryGoBack_FromConfirmation_ReturnsTrue()
    {
        using var step = new ExposureModeStepViewModel();
        step.OnEnter(Context, NavigationDirection.Forward);
        step.SelectedMode = ExposureMode.TailscaleServe;
        step.TryAdvance(); // → confirmation

        var result = step.TryGoBack();

        Assert.True(result);
        Assert.Equal(0, step.CurrentSubStep);
    }

    [Fact]
    public void TryGoBack_FromSubStep0_ReturnsFalse()
    {
        using var step = new ExposureModeStepViewModel();
        step.OnEnter(Context, NavigationDirection.Forward);

        var result = step.TryGoBack();

        Assert.False(result);
    }

    [Theory]
    [InlineData(ExposureMode.TailscaleFunnel, true)]
    [InlineData(ExposureMode.CloudflareTunnel, true)]
    [InlineData(ExposureMode.TailscaleServe, false)]
    [InlineData(ExposureMode.Local, false)]
    public void IsHighRisk_MatchesExpectation(ExposureMode mode, bool expected)
    {
        using var step = new ExposureModeStepViewModel();
        step.SelectedMode = mode;

        Assert.Equal(expected, step.IsHighRisk);
    }

    [Theory]
    [InlineData(ExposureMode.Local, 1)]
    [InlineData(ExposureMode.ReverseProxy, 4)]
    [InlineData(ExposureMode.TailscaleServe, 2)]
    [InlineData(ExposureMode.TailscaleFunnel, 2)]
    [InlineData(ExposureMode.CloudflareTunnel, 2)]
    public void SubStepCount_MatchesMode(ExposureMode mode, int expectedSubStepCount)
    {
        using var step = new ExposureModeStepViewModel();
        step.SelectedMode = mode;

        Assert.Equal(expectedSubStepCount, step.SubStepCount);
    }

    // ── Reverse proxy — sub-step navigation ──────────────────────────────────

    [Fact]
    public void TryAdvance_ReverseProxy_WalksMode_Host_TrustedProxies_Notice()
    {
        using var step = new ExposureModeStepViewModel();
        step.OnEnter(Context, NavigationDirection.Forward);
        step.SelectedMode = ExposureMode.ReverseProxy;

        Assert.True(step.TryAdvance());
        Assert.Equal(step.ReverseProxyHostSubStep, step.CurrentSubStep);

        Assert.True(step.TryAdvance());
        Assert.Equal(step.ReverseProxyTrustedProxiesSubStep, step.CurrentSubStep);

        // Gate: blocked on empty trusted proxies. Returns true ("handled — staying put")
        // so the orchestrator does NOT interpret it as step-complete and skip ahead.
        // The sub-step pointer must not move.
        Assert.True(step.TryAdvance());
        Assert.Equal(step.ReverseProxyTrustedProxiesSubStep, step.CurrentSubStep);

        step.TrustedProxies = ["10.0.0.0/24"];

        Assert.True(step.TryAdvance());
        Assert.Equal(step.NoticeSubStep, step.CurrentSubStep);

        Assert.False(step.TryAdvance()); // step complete
    }

    [Fact]
    public void TryGoBack_ReverseProxy_FromNotice_WalksBackThroughEachSubStep()
    {
        using var step = new ExposureModeStepViewModel();
        step.OnEnter(Context, NavigationDirection.Forward);
        step.SelectedMode = ExposureMode.ReverseProxy;
        step.Host = "10.0.0.5";
        step.TrustedProxies = ["10.0.0.0/24"];

        step.TryAdvance(); // host
        step.TryAdvance(); // trusted proxies
        step.TryAdvance(); // notice
        Assert.Equal(step.NoticeSubStep, step.CurrentSubStep);

        Assert.True(step.TryGoBack());
        Assert.Equal(step.ReverseProxyTrustedProxiesSubStep, step.CurrentSubStep);

        Assert.True(step.TryGoBack());
        Assert.Equal(step.ReverseProxyHostSubStep, step.CurrentSubStep);

        Assert.True(step.TryGoBack());
        Assert.Equal(0, step.CurrentSubStep);

        Assert.False(step.TryGoBack());
    }

    [Fact]
    public void OnEnter_Back_AfterModeDowngrade_ClampsToNewSubStepCount()
    {
        // Operator selects reverse-proxy, walks to the notice (sub-step 3),
        // leaves this wizard step, comes back via Back, switches mode to Local.
        // The high-water mark from reverse-proxy (3) must NOT restore us past
        // Local's max sub-step index (SubStepCount - 1 == 0).
        using var step = new ExposureModeStepViewModel();
        step.OnEnter(Context, NavigationDirection.Forward);
        step.SelectedMode = ExposureMode.ReverseProxy;
        step.TrustedProxies = ["10.0.0.0/24"];
        step.TryAdvance();
        step.TryAdvance();
        step.TryAdvance();
        Assert.Equal(3, step.CurrentSubStep);

        step.OnLeave();
        step.SelectedMode = ExposureMode.Local;
        step.OnEnter(Context, NavigationDirection.Back);

        Assert.InRange(step.CurrentSubStep, 0, step.SubStepCount - 1);
    }
}
