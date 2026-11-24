using System.Globalization;
using Baton.Core.Resources;

namespace Baton.UiTests;

/// <summary>
/// The UI tests start in Italian whatever the language of the machine (the CI runs in English), as the core tests do
/// (<c>TestIsolation.ItalianTexts</c>): a test that presumes Italian must not pass only because another test applied it first.
/// </summary>
public sealed class StartingCultureTests
{
    [Fact]
    public void TestProcess_StartsInItalian_WhateverTheMachineIs()
    {
        Assert.Equal("it-IT", CultureInfo.DefaultThreadCurrentCulture?.Name);
        Assert.Equal("it-IT", CultureInfo.DefaultThreadCurrentUICulture?.Name);
        Assert.Equal("it-IT", Strings.Culture?.Name);
    }

    [Fact]
    public void ANewThread_StartsInItalian()
    {
        string? name = null;
        var thread = new Thread(() => name = CultureInfo.CurrentCulture.Name + "/" + CultureInfo.CurrentUICulture.Name);
        thread.Start();
        thread.Join();
        Assert.Equal("it-IT/it-IT", name);
    }
}
