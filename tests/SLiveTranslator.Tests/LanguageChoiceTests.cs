using System.Linq;
using SLiveTranslator.Models;
using SLiveTranslator.UI;
using Xunit;

namespace SLiveTranslator.Tests;

/// <summary>The languages on the Translation page and in the wizard: what the game is in, and what it is translated into.</summary>
public class LanguageChoiceTests
{
    static SettingsViewModel Page(TempDir dir, out FakeHost host, string target)
    {
        host = new FakeHost(dir.File("Profiles"));
        host.Current.General.TargetLanguage = target;
        return new SettingsViewModel(host, new FakeScheduler().Delay) { Prompts = new FakePrompts() };
    }

    [Fact]
    public void An_english_windows_translates_into_english_until_another_language_is_picked()
    {
        using var dir = new TempDir();
        var vm = Page(dir, out var host, "en"); // the default on an English Windows
        Assert.True(vm.Translation.SameLanguages);

        vm.Welcome.Translation.SelectedTargetLanguage = vm.Translation.TargetLanguages.Single(l => l.Value == "vi");

        Assert.False(vm.Translation.SameLanguages);
        Assert.Equal("Tiếng Việt (vi)", vm.Translation.SelectedTargetLanguage!.Label);
        Assert.True(vm.HasChanges);
        Assert.True(vm.Save());
        Assert.Equal("vi", host.Saves.Single().Settings.General.TargetLanguage);
    }

    [Fact]
    public void The_game_language_is_picked_from_what_windows_can_read_and_counts_for_the_warning()
    {
        using var dir = new TempDir();
        var vm = Page(dir, out var host, "ja");
        host.OcrLanguages = ["en-US", "ja"];
        vm.Translation.Reload();
        Assert.Equal(["", "en-US", "ja"], vm.Translation.GameLanguages.Select(l => l.Value));
        Assert.False(vm.Translation.SameLanguages);

        vm.Translation.SelectedGameLanguage = vm.Translation.GameLanguages[2];

        Assert.Equal("ja", vm.Working.General.OcrLanguage);
        Assert.True(vm.Translation.SameLanguages);
    }

    [Fact]
    public void A_saved_language_outside_the_list_is_shown_and_kept()
    {
        using var dir = new TempDir();
        var vm = Page(dir, out _, "sv");

        Assert.Equal("sv", vm.Translation.SelectedTargetLanguage!.Value);
        Assert.False(vm.HasChanges);
        Assert.False(LangCodes.Same("auto", "en")); // the source is not known: let the service decide
        Assert.Equal("not-a-language-x", LangCodes.Label("not-a-language-x"));
    }
}
