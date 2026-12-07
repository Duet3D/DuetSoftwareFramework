using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.General;

/// <summary>M552, the network state, and the other network codes DuetPiManagementPlugin answers</summary>
[TestFixture]
[GCode("M552", "M553", "M554", "M587", "M588", "M589")]
public class M552Tests : BenchFixture
{
    /// <summary>
    /// M552 says it needs DuetPiManagementPlugin, which answers it when it is running and is not here
    /// </summary>
    /// <remarks>
    /// RRF GCodes2.cpp case 552 configures and reports its own network interfaces; the SBC's belong to the plugin
    /// (rrf-differences.md section 1)
    /// </remarks>
    [TestCase("M552")]
    [TestCase("M552 S1")]
    [RrfDifference]
    public async Task M552IsLeftToTheManagementPlugin(string code)
    {
        await using Bench bench = await Bench.StartAsync();
        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsWarning("reserved - requires DuetPiManagementPlugin"));
    }

    /// <summary>
    /// The netmask, gateway, remembered WiFi networks and access point codes say they need DuetPiManagementPlugin, as M552 does
    /// </summary>
    /// <remarks>
    /// RRF GCodes2.cpp cases 553, 554, 587, 588 and 589 configure its own network interfaces; the SBC's belong to the plugin
    /// (rrf-differences.md section 1)
    /// </remarks>
    [TestCase("M553 P255.255.255.0")]
    [TestCase("M554 P192.168.1.1")]
    [TestCase("M587 S\"ssid\" P\"password\"")]
    [TestCase("M587.1")]
    [TestCase("M587.2")]
    [TestCase("M588 S\"ssid\"")]
    [TestCase("M589 S\"ssid\" P\"password\"")]
    [RrfDifference]
    public async Task TheOtherNetworkCodesAreLeftToTheManagementPlugin(string code)
    {
        await using Bench bench = await Bench.StartAsync();
        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsWarning("reserved - requires DuetPiManagementPlugin"));
    }
}
