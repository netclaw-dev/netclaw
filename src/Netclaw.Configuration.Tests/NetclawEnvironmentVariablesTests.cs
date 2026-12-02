// -----------------------------------------------------------------------
// <copyright file="NetclawEnvironmentVariablesTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Collections;
using Xunit;

namespace Netclaw.Configuration.Tests;

public sealed class NetclawEnvironmentVariablesTests
{
    [Fact]
    public void Variables_that_differ_only_in_case_name_the_one_whose_value_wins()
    {
        var environment = new Hashtable
        {
            ["NETCLAW_Slack__Mode"] = "first",
            ["NETCLAW_SLACK__MODE"] = "second",
            ["NETCLAW_HOME"] = "/home/netclaw",
        };

        Assert.Equal("NETCLAW_SLACK__MODE", NetclawEnvironmentVariables.VariableNameFor("Slack:Mode", "second", environment));
        Assert.Equal("NETCLAW_Slack__Mode", NetclawEnvironmentVariables.VariableNameFor("Slack:Mode", "first", environment));
    }

    [Fact]
    public void Variables_with_the_same_value_are_all_named()
    {
        var environment = new Hashtable
        {
            ["NETCLAW_Slack__Mode"] = "same",
            ["netclaw_slack__mode"] = "same",
        };

        Assert.Equal(
            "NETCLAW_Slack__Mode or netclaw_slack__mode",
            NetclawEnvironmentVariables.VariableNameFor("Slack:Mode", "same", environment));
    }

    [Fact]
    public void A_single_match_and_no_match_give_one_name()
    {
        var environment = new Hashtable { ["netclaw_Slack__Mode"] = "x" };

        Assert.Equal("netclaw_Slack__Mode", NetclawEnvironmentVariables.VariableNameFor("Slack:Mode", "x", environment));
        Assert.Equal("NETCLAW_Slack__Other", NetclawEnvironmentVariables.VariableNameFor("Slack:Other", null, environment));
    }
}
