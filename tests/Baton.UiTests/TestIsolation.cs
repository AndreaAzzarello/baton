using System.Runtime.CompilerServices;
using Baton.Core.Platform;

namespace Baton.UiTests;

/// <summary>Runs before any test: as in the core tests, touching the real registry throws and fails the test.</summary>
internal static class TestIsolation
{
    [ModuleInitializer]
    internal static void ForbidRealRegistry() => WindowsUserRegistry.Forbidden = true;

    /// <summary>Same for the user's own pipe: a test that would message the installed app fails instead.</summary>
    [ModuleInitializer]
    internal static void ForbidRealPipe() => Baton.Core.Integration.ChannelClient.ForbidDefaultPipe = true;

    /// <summary>
    /// Every UI test starts in Italian, whatever the language of the machine (the CI runs in English), as in the core tests: the
    /// tests restore Italian after a change (<c>Localizer.Apply(AppLanguage.Italian)</c>), so this is the same starting point.
    /// SetCulture sets the default culture of every thread and Strings.Culture, and loads no window.
    /// </summary>
    [ModuleInitializer]
    internal static void ItalianTexts() => Baton.App.Services.Localizer.SetCulture(Baton.Core.AppLanguage.Italian);
}
