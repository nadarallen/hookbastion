using HookBastion.Core;
using Xunit;

namespace HookBastion.Core.Tests;

public sealed class AssemblyTests
{
    [Fact]
    public void Assembly_Loads_HasExpectedName()
    {
        string? name = typeof(HookBastionInfo).Assembly.GetName().Name;
        Assert.Equal("HookBastion.Core", name);
    }
}
