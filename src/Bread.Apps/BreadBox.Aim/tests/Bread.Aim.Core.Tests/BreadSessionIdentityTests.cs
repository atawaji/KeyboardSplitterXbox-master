using System.Text.RegularExpressions;
using Bread.Aim.Core;
using Bread.Integrations.Protocol;
using Xunit;

namespace Bread.Aim.Core.Tests;

public class BreadSessionIdentityTests
{
    [Fact]
    public void Session_identity_is_protocol_valid_and_uses_aim_prefix()
    {
        var identity = BreadBridgeDefaults.CreateSessionIdentity();

        Assert.StartsWith(BreadBridgeDefaults.SessionClientIdPrefix, identity.ClientId);
        Assert.True(IntegrationProtocol.IsValidClientId(identity.ClientId));
        Assert.True(IntegrationProtocol.IsValidClientName(identity.ClientName));
        Assert.Contains(BreadBridgeDefaults.ClientName, identity.ClientName);
        Assert.False(string.Equals(identity.ClientId, BreadBridgeDefaults.ClientId, StringComparison.Ordinal));
    }

    [Fact]
    public void Session_identity_is_fresh_for_every_call()
    {
        var first = BreadBridgeDefaults.CreateSessionIdentity();
        var second = BreadBridgeDefaults.CreateSessionIdentity();

        Assert.NotEqual(first.ClientId, second.ClientId);
        Assert.NotEqual(first.ClientName, second.ClientName);
        Assert.Matches(new Regex("^[a-z0-9][a-z0-9._-]{1,47}$"), first.ClientId);
        Assert.Matches(new Regex("^[a-z0-9][a-z0-9._-]{1,47}$"), second.ClientId);
    }

    [Fact]
    public void Default_bridge_construction_uses_fresh_session_identity()
    {
        var first = new BreadBridge();
        var second = new BreadBridge();

        Assert.NotEqual(first.ClientId, second.ClientId);
        Assert.StartsWith(BreadBridgeDefaults.SessionClientIdPrefix, first.ClientId);
        Assert.True(IntegrationProtocol.IsValidClientId(first.ClientId));
        Assert.True(IntegrationProtocol.IsValidClientName(first.ClientName));
        Assert.True(IntegrationProtocol.IsValidClientId(second.ClientId));
        Assert.True(IntegrationProtocol.IsValidClientName(second.ClientName));
    }

    [Fact]
    public void Explicit_identity_is_preserved()
    {
        var bridge = new BreadBridge("breadbox.aim.explicit", "Custom Name");

        Assert.Equal("breadbox.aim.explicit", bridge.ClientId);
        Assert.Equal("Custom Name", bridge.ClientName);
    }
}
