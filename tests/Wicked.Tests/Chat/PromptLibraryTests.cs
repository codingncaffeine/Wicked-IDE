using Wicked.App.Assistant;

namespace Wicked.Tests.Chat;

public sealed class PromptLibraryTests
{
    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void SavedPromptsComeFromTheConfigFolderAndTheProjectAndTheProjectsWin()
    {
        using var profile = new TempProfile();
        var config = Path.Combine(profile.Root, "config");
        var project = Path.Combine(profile.Root, "project");
        Write(Path.Combine(config, "prompts", "review.md"), "Review this, as I like it done everywhere.");
        Write(Path.Combine(config, "prompts", "Explain.md"), "---\ndescription: \"Explain it to a newcomer\"\nmodel: any\n---\n\nExplain $ARGUMENTS simply.\n");
        Write(Path.Combine(config, "prompts", "clear.md"), "This name is the chat's own.");
        Write(Path.Combine(config, "prompts", "not a name.md"), "Spaces cannot be typed after a slash.");
        Write(Path.Combine(config, "prompts", "notes.txt"), "Not a prompt file.");
        Write(Path.Combine(project, ".wicked", "prompts", "review.md"), "# Review for this project\n\nCheck $ARGUMENTS against docs/style.md.");
        Write(Path.Combine(project, ".github", "prompts", "tests.prompt.md"), "---\ndescription: Write tests\n---\nWrite tests for ${input}.");
        Write(Path.Combine(project, ".claude", "commands", "ship.md"), "Prepare the release.");

        var prompts = PromptLibrary.LoadPrompts(config, project);

        Assert.Equal(["explain", "review", "ship", "tests"], prompts.Select(p => p.Name));
        var review = prompts.Single(p => p.Name == "review");
        Assert.StartsWith(project, review.Path, StringComparison.Ordinal);
        Assert.Equal("Review for this project", review.Description); // no "description": the first line, without its marks
        Assert.Equal(("Explain it to a newcomer", "Explain $ARGUMENTS simply."), (prompts[0].Description, prompts[0].Body));
        // With no project open, only the user's own.
        Assert.Equal(["explain", "review"], PromptLibrary.LoadPrompts(config, null).Select(p => p.Name));
        Assert.Empty(PromptLibrary.LoadPrompts(Path.Combine(profile.Root, "nowhere"), null));
    }

    [Theory]
    [InlineData("/review the parser", "review", "the parser")]
    [InlineData("  /Review", "review", "")]
    [InlineData("/tests\nsrc/a.cs\nsrc/b.cs", "tests", "src/a.cs\nsrc/b.cs")]
    public void ASlashAndANameIsACommandWithWhatFollowsIt(string draft, string name, string arguments) =>
        Assert.Equal((name, arguments), PromptLibrary.Split(draft));

    [Theory]
    [InlineData("review the parser")]
    [InlineData("/")]
    [InlineData("/usr/bin/env is missing")]
    [InlineData("/ review")]
    [InlineData("a/b")]
    public void TextThatOnlyLooksLikeOneIsNot(string draft) => Assert.Null(PromptLibrary.Split(draft));

    [Fact]
    public void WhatIsTypedAfterTheNameGoesWhereThePromptAsksOrAfterIt()
    {
        SavedPrompt Prompt(string body) => new("p", "", body, "p.md");

        Assert.Equal("Check the parser twice: the parser.", PromptLibrary.Expand(Prompt("Check $ARGUMENTS twice: $ARGUMENTS."), "the parser"));
        Assert.Equal("Write tests for the parser.", PromptLibrary.Expand(Prompt("Write tests for ${input}."), "the parser"));
        Assert.Equal("Review this.\n\nthe parser", PromptLibrary.Expand(Prompt("Review this."), "the parser"));
        Assert.Equal("Review this.", PromptLibrary.Expand(Prompt("Review this."), ""));
        Assert.Equal("Check  now.", PromptLibrary.Expand(Prompt("Check $ARGUMENTS now."), ""));
    }

    [Fact]
    public void SkillsAreFoldersWithASkillFileAndTheProjectsWin()
    {
        using var profile = new TempProfile();
        var config = Path.Combine(profile.Root, "config");
        var project = Path.Combine(profile.Root, "project");
        Write(Path.Combine(config, "skills", "releases", "SKILL.md"), "---\nname: releases\ndescription: How I cut a release\n---\nTag last.");
        Write(Path.Combine(config, "skills", "empty-folder", "notes.md"), "No SKILL.md here.");
        Write(Path.Combine(project, ".claude", "skills", "migrations", "SKILL.md"), "# Database migrations\n\nNever edit an applied one.");
        Write(Path.Combine(project, ".wicked", "skills", "releases", "SKILL.md"), "---\nname: releases\ndescription: How this project cuts a release\n---\nRun the gate first.");

        var skills = PromptLibrary.LoadSkills(config, project);

        Assert.Equal(["migrations", "releases"], skills.Select(s => s.Name));
        Assert.Equal("Database migrations", skills[0].Description);
        Assert.Equal("How this project cuts a release", skills[1].Description);
        Assert.StartsWith(project, skills[1].Path, StringComparison.Ordinal);
        Assert.Equal("How I cut a release", Assert.Single(PromptLibrary.LoadSkills(config, null)).Description);
    }
}
