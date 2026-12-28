using System;
using System.IO;
using System.Linq;
using SLiveTranslator.Services;
using SLiveTranslator.Translation;
using SLiveTranslator.UI;
using SLiveTranslator.UI.Pages;
using Xunit;

namespace SLiveTranslator.Tests;

/// <summary>Picking a profile's game: from the running programs or an .exe file, with a warning when another profile has it.</summary>
public class ProfileProgramTests
{
    static (FakeHost Host, ProfileEditorViewModel Editor, FakePrompts Prompts, SettingsViewModel Vm) Make(TempDir dir)
    {
        var host = new FakeHost(dir.File("Profiles"));
        host.Profiles.Save(new GameProfile { Id = "first", Name = "First game", ProcessNames = ["game1.exe"] });
        host.Profiles.Save(new GameProfile { Id = "second", Name = "Second game" });
        var prompts = new FakePrompts();
        var vm = new SettingsViewModel(host, new FakeScheduler().Delay) { Prompts = prompts };
        vm.Profiles.EditTarget = host.Profiles.Find("second");
        return (host, vm.Profiles, prompts, vm);
    }

    [Fact]
    public void A_running_program_is_picked_from_the_list_and_saved_with_the_profile()
    {
        using var dir = new TempDir();
        var (host, editor, prompts, vm) = Make(dir);
        host.Programs.Add(new RunningProgram("game2", "Second Game – Chapter 1"));

        editor.ProgramsOpened();
        Assert.Equal("Second Game – Chapter 1  (game2)", Assert.Single(editor.Programs).Label);
        editor.ProgramsClosed(null); // closed without picking
        Assert.Equal("", editor.ProcessNames);
        editor.ProgramsOpened();
        editor.ProgramsClosed(editor.Programs[0]);

        Assert.Equal("game2", editor.ProcessNames);
        Assert.Empty(editor.Programs);
        Assert.Equal("", editor.DuplicatePrograms);
        Assert.Empty(prompts.Messages);
        Assert.True(vm.Save());
        Assert.Equal("second", host.Profiles.Resolve(GameProfileStore.Auto, "game2", "en", "vi")?.Id);
    }

    [Fact]
    public void A_program_of_another_profile_is_warned_about_when_picked_and_while_it_stays()
    {
        using var dir = new TempDir();
        var (_, editor, prompts, _) = Make(dir);

        editor.ProgramsClosed(new RunningProgram("GAME1", "First")); // names ignore case and ".exe"

        const string warning = "GAME1 is also in the profile \"First game\". Automatic uses only one profile per program, so remove it from one of them.";
        Assert.Equal((warning, MessageKind.Warning), (prompts.Messages.Single().Text, prompts.Messages.Single().Kind));
        Assert.Equal(warning, editor.DuplicatePrograms);

        editor.ProcessNames = "game3";
        Assert.Equal("", editor.DuplicatePrograms);
        editor.ProcessNames = "game3, game1"; // typed by hand
        Assert.Contains("First game", editor.DuplicatePrograms);
    }

    [Fact]
    public void An_exe_file_can_be_browsed_for_and_one_already_there_is_not_added_twice()
    {
        using var dir = new TempDir();
        var (_, editor, prompts, _) = Make(dir);
        editor.ProcessNames = "launcher";
        prompts.OpenFile = @"D:\Games\My Game\MyGame-Win64.exe";

        editor.BrowseProgramCommand.Execute(null);
        Assert.Equal("launcher, MyGame-Win64", editor.ProcessNames);
        editor.BrowseProgramCommand.Execute(null);

        Assert.Equal("launcher, MyGame-Win64", editor.ProcessNames);
        Assert.Equal("MyGame-Win64 is in this profile already.", prompts.Messages.Single().Text);
    }

    [Fact]
    public void The_list_has_one_entry_per_program_front_window_first_without_this_app_and_windows_own()
    {
        string? NameOf(int id) => id switch { 1 => "game2", 2 => "explorer", 3 => "SLiveTranslator", 4 => "browser", 5 => "Game2", _ => null };

        var list = RunningPrograms.From([(1, "Second Game"), (2, "Downloads"), (3, "Settings"), (5, "Second Game log"), (6, "gone"), (4, "News")], NameOf, ownProcessId: 3);

        Assert.Equal([new RunningProgram("game2", "Second Game"), new RunningProgram("browser", "News")], list);
        Assert.All(RunningPrograms.List(), p => Assert.True(p.ProcessName.Length > 0 && p.Title.Length > 0)); // the real windows of this PC
    }
}
