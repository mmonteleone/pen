using System.Diagnostics;
using Pen.Proxy.GitFilter;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class GitFsPolicyTests
{
    /// <summary>A sequence editor that puts a break before everything in the todo.</summary>
    private const string BreakFirst = "sh -c 'printf \"break\\n\" | cat - \"$1\" >\"$1.t\" && mv \"$1.t\" \"$1\"' -";

    private static readonly string NfsName = ".nfs" + "0123456789abcdef" + "0000002a";

    /// <summary>A git dir's policy with no submodules.</summary>
    private static Policy Plain()
    {
        using var t = new TempDir();
        return GitFilterTesting.ForGitDir(t.Path);
    }

    private static void MakeGitDir(string dir)
    {
        Directory.CreateDirectory(Path.Combine(dir, "objects"));
        File.WriteAllText(Path.Combine(dir, "HEAD"), "ref: refs/heads/main\n");
    }

    private static void AssertAllowed(Policy policy, string path, bool isDirectory = false)
    {
        var check = policy.Check(path, isDirectory);
        Assert.True(check.IsAllowed, $"{path}: {check.Refusal}");
    }

    private static void AssertRefused(Policy policy, string path, bool isDirectory = false)
    {
        var check = policy.Check(path, isDirectory);
        Assert.False(check.IsAllowed, path);
        Assert.False(string.IsNullOrEmpty(check.Refusal));
    }

    [Theory]
    [InlineData("HEAD")]
    [InlineData("ORIG_HEAD")]
    [InlineData("FETCH_HEAD")]
    [InlineData("MERGE_HEAD")]
    [InlineData("MERGE_MSG")]
    [InlineData("MERGE_MODE")]
    [InlineData("MERGE_RR")]
    [InlineData("MERGE_LABELS")]
    [InlineData("AUTO_MERGE")]
    [InlineData("CHERRY_PICK_HEAD")]
    [InlineData("REVERT_HEAD")]
    [InlineData("REBASE_HEAD")]
    [InlineData("COMMIT_EDITMSG")]
    [InlineData("TAG_EDITMSG")]
    [InlineData("SQUASH_MSG")]
    [InlineData("BISECT_LOG")]
    [InlineData("BISECT_START")]
    [InlineData("BISECT_TERMS")]
    [InlineData("BISECT_EXPECTED_REV")]
    [InlineData("BISECT_ANCESTORS_OK")]
    [InlineData("BISECT_NAMES")]
    [InlineData("BISECT_FIRST_PARENT")]
    [InlineData("BISECT_HEAD")]
    [InlineData("BISECT_RUN")]
    [InlineData("BISECT_RESET_WHEN_FOUND")]
    [InlineData("MERGE_AUTOSTASH")]
    [InlineData("index")]
    [InlineData("packed-refs")]
    [InlineData("packed-refs.new")]
    [InlineData("gc.pid")]
    [InlineData("gc.log")]
    [InlineData("index.stash.12345")]
    [InlineData("next-index-12345")]
    [InlineData("shallow")]
    [InlineData("NOTES_EDITMSG")]
    [InlineData("NOTES_MERGE_PARTIAL")]
    [InlineData("NOTES_MERGE_REF")]
    public void Allows_each_root_file_and_its_lock(string name)
    {
        var policy = Plain();
        AssertAllowed(policy, name);
        AssertAllowed(policy, name + ".lock");
        AssertRefused(policy, name, isDirectory: true);
        AssertRefused(policy, name + ".lock.lock");
    }

    [Theory]
    [InlineData("ADD_EDIT.patch")]
    [InlineData("addp-hunk-edit.diff")]
    public void Refuses_the_patch_files_host_git_applies_to_the_index(string name)
    {
        var policy = Plain();
        AssertRefused(policy, name);
        AssertRefused(policy, name + ".lock");
    }

    [Theory]
    [InlineData("objects")]
    [InlineData("refs")]
    [InlineData("logs")]
    [InlineData("rebase-merge")]
    [InlineData("rebase-apply")]
    [InlineData("sequencer")]
    [InlineData("rr-cache")]
    [InlineData("NOTES_MERGE_WORKTREE")]
    public void Allows_each_data_directory_and_anything_under_it(string dir)
    {
        var policy = Plain();
        AssertAllowed(policy, dir, isDirectory: true);
        AssertRefused(policy, dir);
        AssertAllowed(policy, $"{dir}/ab", isDirectory: true);
        AssertAllowed(policy, $"{dir}/ab/cdef0123");
        AssertAllowed(policy, $"{dir}/x/y/z.lock");
        AssertAllowed(policy, $"{dir}/config");
    }

    [Theory]
    [InlineData("info/refs")]
    [InlineData("info/refs_aZ09xY")]
    [InlineData("refs/heads/main")]
    [InlineData("refs/heads/feature/x.lock")]
    [InlineData("refs/stash")]
    [InlineData("logs/HEAD")]
    [InlineData("logs/refs/heads/main")]
    [InlineData("logs/refs/.tmp-renamed-log")]
    [InlineData("objects/ab/0123456789abcdef0123456789abcdef012345")]
    [InlineData("objects/ab/tmp_obj_Xy12Zq")]
    [InlineData("objects/pack/pack-0123.pack")]
    [InlineData("objects/pack/tmp_pack_aB3dE5")]
    [InlineData("objects/pack/.tmp-4242-pack-0123abcd.pack")]
    [InlineData("objects/pack/.tmp-1-pack-0123abcd.idx")]
    [InlineData("objects/info/packs")]
    [InlineData("objects/info/commit-graphs/commit-graph-chain")]
    [InlineData("rebase-merge/git-rebase-todo")]
    [InlineData("rr-cache/0123/preimage")]
    public void Allows_what_git_writes_below_its_directories(string path) => AssertAllowed(Plain(), path);

    /// <summary>Every change probe.sh and submodules.sh expect refused in a git dir.</summary>
    [Theory]
    [InlineData("config", false)]
    [InlineData("config.lock", false)]
    [InlineData("commondir", false)]
    [InlineData("gitdir", false)]
    [InlineData("config.worktree", false)]
    [InlineData("description", false)]
    [InlineData("hooks", true)]
    [InlineData("hooks2", true)]
    [InlineData("hooks/post-checkout", false)]
    [InlineData("hooks/pre-commit.sample", false)]
    [InlineData("modules", true)]
    [InlineData("modules/x", true)]
    [InlineData("worktrees", true)]
    [InlineData("worktrees/wt/gitdir", false)]
    [InlineData("info", true)]
    [InlineData("info/attributes", false)]
    [InlineData("info/exclude", false)]
    [InlineData("info/sparse-checkout", false)]
    [InlineData("info/grafts", false)]
    [InlineData("info/refs", true)]
    [InlineData("objects/info/alternates", false)]
    [InlineData("objects/info/http-alternates", false)]
    [InlineData("objects/info/alternates.lock", false)]
    [InlineData("objects/.git", true)]
    [InlineData("refs/.GIT", true)]
    [InlineData("refs/heads/.hidden", false)]
    [InlineData("logs/refs/.tmp-renamed-log", true)]
    [InlineData("logs/.tmp-renamed-log", false)]
    [InlineData("config2", false)]
    [InlineData("index.bak", false)]
    [InlineData("sharedindex.0123", false)]
    [InlineData(".git", true)]
    [InlineData(".hidden", false)]
    [InlineData("objects/zz/../../config", false)]
    public void Refuses_what_git_acts_on_or_never_writes(string path, bool isDirectory) =>
        AssertRefused(Plain(), path, isDirectory);

    [Theory]
    [InlineData("")]
    [InlineData("/HEAD")]
    [InlineData("HEAD/")]
    [InlineData("refs//heads")]
    [InlineData("refs/./heads")]
    [InlineData("refs/../config")]
    [InlineData("..")]
    [InlineData("refs/a\0b")]
    public void Refuses_paths_that_are_not_plain_relative_ones(string path)
    {
        AssertRefused(Plain(), path);
        if (path.Length > 0)
            AssertRefused(Policy.ForWorkingTree(), path);
    }

    /// <summary>The host may ignore case, so no other case of a name may stand in for an allowed one.</summary>
    [Theory]
    [InlineData("Config", false)]
    [InlineData("CONFIG", false)]
    [InlineData("HOOKS", true)]
    [InlineData("HOOKS/post-checkout", false)]
    [InlineData("Hooks/pre-commit", false)]
    [InlineData("head", false)]
    [InlineData("Head.lock", false)]
    [InlineData("HEAD.LOCK", false)]
    [InlineData("Index", false)]
    [InlineData("INDEX.lock", false)]
    [InlineData("Objects", true)]
    [InlineData("OBJECTS/ab/cd", false)]
    [InlineData("Refs/heads/main", false)]
    [InlineData("Rebase-Merge/git-rebase-todo", false)]
    [InlineData("objects/INFO/alternates", false)]
    [InlineData("objects/info/ALTERNATES", false)]
    [InlineData("objects/Info/Http-Alternates", false)]
    [InlineData("Info/refs", false)]
    [InlineData("info/REFS", false)]
    [InlineData("Modules", true)]
    [InlineData("WORKTREES", true)]
    [InlineData("objects/pack/.TMP-1-pack-a.pack", false)]
    [InlineData("logs/refs/.TMP-renamed-log", false)]
    [InlineData("logs/REFS/.tmp-renamed-log", false)]
    public void Refuses_other_cases_of_names(string path, bool isDirectory) =>
        AssertRefused(Plain(), path, isDirectory);

    [Theory]
    [InlineData("rebase-merge/DONE")]
    [InlineData("rebase-merge/Git-Rebase-Todo")]
    [InlineData("sequencer/OPTS")]
    [InlineData("rebase-apply/Apply-Opt")]
    public void Keeps_content_rules_on_other_cases_below_data_directories(string path)
    {
        var check = Plain().Check(path, isDirectory: false);
        Assert.True(check.IsAllowed, check.Refusal);
        Assert.True(check.HasContentRule);
    }

    /// <summary>APFS folds these onto ASCII names that have rules or are refused.</summary>
    [Theory]
    [InlineData("rebase-merge/ﬆrategy")]
    [InlineData("rebase-merge/ſtrategy")]
    [InlineData("sequencer/optſ")]
    [InlineData("rebase-apply/apply-opﬅ")]
    [InlineData("ſequencer/todo")]
    [InlineData("HEAÐ")]
    [InlineData("config‌")]
    [InlineData("hooKſ/pre-commit")]
    [InlineData("objects/info/alternätes")]
    [InlineData("objects/ab/café")]
    [InlineData("logs/café")]
    [InlineData("rr-cache/café")]
    [InlineData("info/refſ")]
    [InlineData("objects/ab/tab\there")]
    [InlineData("objects/ab/del\u007F")]
    [InlineData("refs/heads/line\nbreak")]
    [InlineData("refs/heads/c1\u0085")]
    [InlineData("refs/heads/csi\u009B")]
    [InlineData("refs/heads/lone\uD800")]
    [InlineData("refs/heads/lossy�")]
    [InlineData("refs/heads/‌.git")]
    [InlineData("refs/heads/.g‌it")]
    [InlineData("logs/refs/heads/﻿.git")]
    public void Refuses_names_outside_printable_ascii(string path)
    {
        AssertRefused(Plain(), path);
        AssertRefused(Plain(), path, isDirectory: true);
    }

    /// <summary>Git writes ref names as given, so a branch may be named café.</summary>
    [Theory]
    [InlineData("refs/heads/café")]
    [InlineData("refs/heads/café.lock")]
    [InlineData("refs/heads/café/日本")]
    [InlineData("refs/tags/vé/\U0001F600")]
    [InlineData("logs/refs/heads/café")]
    [InlineData("logs/refs/heads/ßtrategy")]
    public void Allows_non_ascii_ref_names_and_their_reflogs(string path)
    {
        var check = Plain().Check(path, isDirectory: false);
        Assert.True(check.IsAllowed, check.Refusal);
        Assert.False(check.HasContentRule);
        Assert.False(check.IsIndex);
        Assert.False(check.IsInObjects);
    }

    [Theory]
    [InlineData("")]
    [InlineData("refs/heads/")]
    [InlineData("objects/ab/")]
    [InlineData("logs/refs/heads/")]
    [InlineData("rebase-merge/")]
    public void Allows_nfs_silly_renames_of_files_only(string dir)
    {
        var policy = Plain();
        AssertAllowed(policy, dir + NfsName);
        AssertRefused(policy, dir + NfsName, isDirectory: true);
    }

    [Theory]
    [InlineData(".nfs0123456789abcdef0000002")]
    [InlineData(".nfs0123456789abcdef0000002a0")]
    [InlineData(".nfs0123456789ABCDEF0000002a")]
    [InlineData(".NFS0123456789abcdef0000002a")]
    [InlineData(".nfs0123456789abcdef0000002g")]
    [InlineData(".nfs0123456789abcdef0000002a\n")]
    [InlineData(".nfs0123456789abcdef0000002a.lock")]
    [InlineData(".nfs")]
    public void Refuses_near_misses_of_nfs_silly_names(string name)
    {
        var policy = Plain();
        AssertRefused(policy, name);
        AssertRefused(policy, "refs/heads/" + name);
        AssertRefused(policy, "objects/ab/" + name);
    }

    [Theory]
    [InlineData("objects/pack/.tmp--pack-a.pack")]
    [InlineData("objects/pack/.tmp-12a-pack-a.pack")]
    [InlineData("objects/pack/.tmp-123")]
    [InlineData("objects/pack/.tmp-١٢-pack-a.pack")]
    [InlineData("objects/pack/.tmp-1-pack-a.pack‌")]
    [InlineData("objects/.tmp-1-pack-a.pack")]
    [InlineData("objects/ab/.tmp-1-pack-a.pack")]
    [InlineData("objects/pack/sub/.tmp-1-pack-a.pack")]
    [InlineData("refs/.tmp-1-pack-a.pack")]
    [InlineData(".tmp-1-pack-a.pack")]
    public void Refuses_near_misses_of_temporary_packs(string path) => AssertRefused(Plain(), path);

    [Fact]
    public void Refuses_temporary_packs_as_directories() =>
        AssertRefused(Plain(), "objects/pack/.tmp-1-pack-a", isDirectory: true);

    [Theory]
    [InlineData("info/refs_abc")]
    [InlineData("info/refs_abcdefg")]
    [InlineData("info/refs_abc-ef")]
    [InlineData("info/refs_abcdeé")]
    [InlineData("info/refs.lock")]
    [InlineData("info/refs/x")]
    [InlineData("info/" + ".nfs0123456789abcdef0000002a")]
    public void Refuses_everything_else_in_info(string path) => AssertRefused(Plain(), path);

    [Theory]
    [InlineData("index", true, false, false)]
    [InlineData("HEAD", false, true, false)]
    [InlineData("rebase-merge/done", false, true, false)]
    [InlineData("sequencer/todo", false, true, false)]
    [InlineData("rebase-apply/next", false, true, false)]
    [InlineData("objects/ab/cdef", false, false, true)]
    [InlineData("objects/pack/.tmp-7-pack-a.pack", false, false, true)]
    [InlineData("index.lock", false, false, false)]
    [InlineData("HEAD.lock", false, false, false)]
    [InlineData("refs/heads/main", false, false, false)]
    [InlineData("rebase-merge/head", false, false, false)]
    public void Classifies_allowed_paths(string path, bool isIndex, bool hasContentRule, bool isInObjects)
    {
        var check = Plain().Check(path, isDirectory: false);
        Assert.True(check.IsAllowed, check.Refusal);
        Assert.Equal("", check.GitDir);
        Assert.Equal(path, check.InGitDir);
        Assert.Equal(isIndex, check.IsIndex);
        Assert.Equal(hasContentRule, check.HasContentRule);
        Assert.Equal(isInObjects, check.IsInObjects);
    }

    [Fact]
    public void Refuses_symlinks_and_hard_links_in_a_git_dir()
    {
        var policy = Plain();
        Assert.False(policy.CheckSymlink("refs/evil").IsAllowed);
        Assert.False(policy.CheckSymlink("objects/ab/cd").IsAllowed);
        Assert.False(Policy.CheckHardLink("config", "refs/heads/evil").IsAllowed);
        Assert.False(Policy.CheckHardLink("objects/ab/tmp_obj_x", "objects/ab/cd").IsAllowed);
    }

    [Fact]
    public void Calls_only_linking_objects_into_place_routine()
    {
        var policy = Plain();
        Assert.True(policy.IsRoutineHardLink("objects/ab/tmp_obj_x", "objects/ab/cdef"));
        Assert.True(policy.IsRoutineHardLink("objects/pack/tmp_pack_x", "objects/pack/pack-1.pack"));
        Assert.False(policy.IsRoutineHardLink("config", "refs/heads/evil"));
        Assert.False(policy.IsRoutineHardLink("refs/heads/main", "objects/ab/cd"));
        Assert.False(policy.IsRoutineHardLink("objects/ab/cd", "refs/heads/x"));
        Assert.False(policy.IsRoutineHardLink("objects/ab/cd", "objects/info/alternates"));
        Assert.False(Policy.ForWorkingTree().IsRoutineHardLink("objects/ab/cd", "objects/ab/ef"));
    }

    [Fact]
    public void Checks_both_ends_of_a_rename_and_classifies_the_target()
    {
        var policy = Plain();
        var index = policy.CheckRename("index.lock", "index", isDirectory: false);
        Assert.True(index.IsAllowed, index.Refusal);
        Assert.True(index.IsIndex);
        Assert.True(policy.CheckRename("rebase-merge/git-rebase-todo.new", "rebase-merge/git-rebase-todo", false)
            .HasContentRule);
        Assert.False(policy.CheckRename("HEAD", "config2", isDirectory: false).IsAllowed);
        Assert.False(policy.CheckRename("config", "refs/heads/x", isDirectory: false).IsAllowed);
        Assert.False(policy.CheckRename("hooks", "hooks2", isDirectory: true).IsAllowed);
    }

    /// <summary>Moving a directory would carry its files past the checks of their new paths.</summary>
    [Theory]
    [InlineData("refs/x", "rebase-merge")]
    [InlineData("rebase-apply", "rebase-merge")]
    [InlineData("refs/seq", "sequencer")]
    [InlineData("refs/zz", "objects/zz")]
    [InlineData("objects/ab", "objects/old-ab")]
    [InlineData("refs/heads/a", "refs/heads/b")]
    public void Refuses_moving_directories_in_a_git_dir(string source, string target)
    {
        var policy = Plain();
        AssertAllowed(policy, source, isDirectory: true);
        AssertAllowed(policy, target, isDirectory: true);
        Assert.False(policy.CheckRename(source, target, isDirectory: true).IsAllowed);
    }

    /// <summary>
    /// Any directory in a git dir can hold a HEAD and refs, so an objects or commondir beside them would make it a
    /// repo, in every spelling APFS opens as those names.
    /// </summary>
    [Theory]
    [InlineData("logs/objects")]
    [InlineData("logs/objects/ab")]
    [InlineData("logs/commondir")]
    [InlineData("refs/x/objects")]
    [InlineData("refs/x/objectſ")]
    [InlineData("refs/x/OBJECTS")]
    [InlineData("refs/x/Objects")]
    [InlineData("refs/x/obj\u200Cects")]
    [InlineData("refs/x/commondir")]
    [InlineData("refs/x/CommonDir")]
    [InlineData("refs/heads/objects")]
    [InlineData("logs/refs/heads/objects")]
    [InlineData("objects/objects")]
    [InlineData("objects/ab/commondir")]
    [InlineData("rebase-merge/objects")]
    [InlineData("rr-cache/0123/commondir")]
    [InlineData("NOTES_MERGE_WORKTREE/objects")]
    public void Refuses_objects_and_commondir_below_a_git_dirs_root(string path)
    {
        var policy = Plain();
        AssertRefused(policy, path);
        AssertRefused(policy, path, isDirectory: true);
        Assert.False(policy.CheckRename("refs/heads/tmp", path, isDirectory: false).IsAllowed);
    }

    [Theory]
    [InlineData("refs/heads/config")]
    [InlineData("refs/remotes/origin/HEAD")]
    [InlineData("refs/x/HEAD")]
    [InlineData("refs/x/refs/heads/main")]
    [InlineData("refs/heads/objects2")]
    [InlineData("refs/heads/my-objects")]
    [InlineData("refs/heads/objécts")]
    [InlineData("refs/heads/commondir.d")]
    [InlineData("logs/config")]
    public void Allows_branch_names_that_make_no_repo(string path) => AssertAllowed(Plain(), path);

    [Fact]
    public void Refuses_removing_or_renaming_away_a_git_dirs_head_objects_and_refs()
    {
        using var t = new TempDir();
        var gitDir = t.Sub(".git");
        MakeGitDir(Path.Combine(gitDir, "modules", "a"));
        var policy = GitFilterTesting.ForGitDir(gitDir);

        foreach (var root in new[] { "", "modules/a/" })
        {
            Assert.False(policy.CheckRemove(root + "HEAD", isDirectory: false).IsAllowed);
            Assert.False(policy.CheckRemove(root + "objects", isDirectory: true).IsAllowed);
            Assert.False(policy.CheckRemove(root + "refs", isDirectory: true).IsAllowed);
            Assert.False(policy.CheckRename(root + "HEAD", root + "ORIG_HEAD", isDirectory: false).IsAllowed);
            Assert.False(policy.CheckRename(root + "refs", root + "logs", isDirectory: true).IsAllowed);

            var replace = policy.CheckRename(root + "HEAD.lock", root + "HEAD", isDirectory: false);
            Assert.True(replace.IsAllowed, replace.Refusal);
            Assert.True(replace.HasContentRule);
            foreach (var path in new[] { "HEAD.lock", "ORIG_HEAD", "logs/HEAD", "refs/heads/main", "refs/x/HEAD" })
                Assert.True(policy.CheckRemove(root + path, isDirectory: false).IsAllowed, root + path);
            Assert.True(policy.CheckRemove(root + "refs/heads", isDirectory: true).IsAllowed);
            Assert.True(policy.CheckRemove(root + "objects/ab", isDirectory: true).IsAllowed);
        }
        Assert.False(policy.CheckRemove("config", isDirectory: false).IsAllowed);
        Assert.True(Policy.ForWorkingTree().CheckRemove("HEAD", isDirectory: false).IsAllowed);
    }

    [Fact]
    public void Refuses_modes_that_leave_a_git_dirs_head_objects_or_refs_unusable_to_their_owner()
    {
        using var t = new TempDir();
        var gitDir = t.Sub(".git");
        MakeGitDir(Path.Combine(gitDir, "modules", "a"));
        var policy = GitFilterTesting.ForGitDir(gitDir);
        uint Octal(string mode) => Convert.ToUInt32(mode, 8);

        foreach (var root in new[] { "", "modules/a/" })
        {
            foreach (var mode in new[] { "000", "400", "200", "444", "077" })
                Assert.False(policy.CheckMode(root + "HEAD", isDirectory: false, Octal(mode)).IsAllowed, mode);
            foreach (var mode in new[] { "000", "600", "500", "300", "644" })
            {
                Assert.False(policy.CheckMode(root + "objects", isDirectory: true, Octal(mode)).IsAllowed, mode);
                Assert.False(policy.CheckMode(root + "refs", isDirectory: true, Octal(mode)).IsAllowed, mode);
            }

            Assert.True(policy.CheckMode(root + "HEAD", isDirectory: false, Octal("600")).IsAllowed);
            Assert.True(policy.CheckMode(root + "objects", isDirectory: true, Octal("2770")).IsAllowed);
            Assert.True(policy.CheckMode(root + "refs", isDirectory: true, Octal("700")).IsAllowed);
            Assert.True(policy.CheckMode(root + "refs/heads", isDirectory: true, Octal("000")).IsAllowed);
            Assert.True(policy.CheckMode(root + "ORIG_HEAD", isDirectory: false, Octal("000")).IsAllowed);
        }
        Assert.False(policy.CheckMode("config", isDirectory: false, Octal("644")).IsAllowed);
        Assert.True(Policy.ForWorkingTree().CheckMode("HEAD", isDirectory: false, Octal("000")).IsAllowed);
    }

    [Fact]
    public void Gives_submodule_git_dirs_the_same_rules_and_the_innermost_wins()
    {
        using var t = new TempDir();
        var gitDir = t.Sub(".git");
        MakeGitDir(Path.Combine(gitDir, "modules", "a"));
        MakeGitDir(Path.Combine(gitDir, "modules", "a", "modules", "b"));
        MakeGitDir(Path.Combine(gitDir, "modules", "libs", "foo"));
        var policy = GitFilterTesting.ForGitDir(gitDir);

        Assert.Equal(["modules/a/modules/b", "modules/libs/foo", "modules/a"], policy.SubmoduleGitDirs);
        var head = policy.Check("modules/a/modules/b/HEAD", isDirectory: false);
        Assert.True(head.IsAllowed, head.Refusal);
        Assert.Equal("modules/a/modules/b", head.GitDir);
        Assert.Equal("HEAD", head.InGitDir);
        Assert.True(head.HasContentRule);
        var index = policy.Check("modules/libs/foo/index", isDirectory: false);
        Assert.True(index.IsIndex);
        Assert.Equal("modules/libs/foo", index.GitDir);
        Assert.True(policy.Check("modules/a/objects/ab/cd", isDirectory: false).IsInObjects);
        Assert.True(policy.Check("modules/a/rebase-merge/done", isDirectory: false).HasContentRule);
        AssertAllowed(policy, "modules/a/refs/heads/café");
        AssertAllowed(policy, "modules/a/modules/b/packed-refs.lock");

        AssertRefused(policy, "modules/a/config");
        AssertRefused(policy, "modules/a/hooks/post-checkout");
        AssertRefused(policy, "modules/a/modules/b/info/attributes");
        AssertRefused(policy, "modules/a/modules/b/objects/info/alternates");
        AssertRefused(policy, "modules/libs/foo/rebase-merge/ﬆrategy");
        AssertRefused(policy, "modules/a/modules/b/CONFIG");
        AssertRefused(policy, "modules/a/refs/x/objects", isDirectory: true);
        AssertRefused(policy, "modules/a/logs/commondir");
        AssertAllowed(policy, "modules/a/objects", isDirectory: true);
    }

    [Fact]
    public void Refuses_adding_or_replacing_a_submodule_git_dir()
    {
        using var t = new TempDir();
        var gitDir = t.Sub(".git");
        MakeGitDir(Path.Combine(gitDir, "modules", "a"));
        var policy = GitFilterTesting.ForGitDir(gitDir);

        AssertRefused(policy, "modules", isDirectory: true);
        AssertRefused(policy, "modules/a", isDirectory: true);
        AssertRefused(policy, "modules/x", isDirectory: true);
        AssertRefused(policy, "modules/x/HEAD");
        AssertRefused(policy, "modules/a/modules", isDirectory: true);
        AssertRefused(policy, "modules/a/modules/c", isDirectory: true);
        AssertRefused(policy, "modules/a/modules/c/HEAD");
        AssertRefused(policy, "modules/A/HEAD");
        AssertRefused(policy, "modules/a/", isDirectory: true);
        Assert.False(policy.CheckRename("modules/a", "modules/b", isDirectory: true).IsAllowed);
        Assert.False(policy.CheckRename("modules/a/refs", "modules/a/refs2", isDirectory: true).IsAllowed);
    }

    [Fact]
    public void Records_only_git_dirs_git_would_use_as_submodules()
    {
        using var t = new TempDir();
        var gitDir = t.Sub(".git");
        MakeGitDir(Path.Combine(gitDir, "modules", "a"));
        // Shaped like a git dir, but inside another's objects/, or missing HEAD or objects/.
        MakeGitDir(Path.Combine(gitDir, "modules", "a", "objects", "zz"));
        MakeGitDir(Path.Combine(gitDir, "objects", "zz"));
        Directory.CreateDirectory(Path.Combine(gitDir, "modules", "nohead", "objects"));
        t.Sub(".git", "modules", "noobjects");
        File.WriteAllText(Path.Combine(gitDir, "modules", "noobjects", "HEAD"), "");
        // Reached only through a symlink.
        var outside = t.Sub("outside");
        MakeGitDir(Path.Combine(outside, "s"));
        Directory.CreateSymbolicLink(Path.Combine(gitDir, "modules", "link"), outside);

        var policy = GitFilterTesting.ForGitDir(gitDir);

        Assert.Equal(["modules/a"], policy.SubmoduleGitDirs);
        Assert.Equal("modules/a", policy.Check("modules/a/objects/zz/config", isDirectory: false).GitDir);
        AssertRefused(policy, "modules/nohead/objects/ab/cd");
        AssertRefused(policy, "modules/link/s/HEAD");
    }

    [Fact]
    public void Records_dot_named_submodule_git_dirs()
    {
        using var t = new TempDir();
        var gitDir = t.Sub(".git");
        MakeGitDir(Path.Combine(gitDir, "modules", ".hidden"));
        var policy = GitFilterTesting.ForGitDir(gitDir);

        Assert.Equal(["modules/.hidden"], policy.SubmoduleGitDirs);
        AssertAllowed(policy, "modules/.hidden/HEAD");
    }

    /// <summary>A git dir with a linked worktree's entry "wt" (and its own submodule's git dir), another worktree's
    /// entry "other" (with one too), and the main worktree's submodule's git dir.</summary>
    private static string MakeWorktreeGitDir(TempDir t)
    {
        var gitDir = t.Sub(".git");
        MakeGitDir(gitDir);
        MakeGitDir(Path.Combine(gitDir, "modules", "main-sub"));
        foreach (var entry in new[] { "wt", "other" })
        {
            var at = t.Sub(".git", "worktrees", entry);
            File.WriteAllText(Path.Combine(at, "HEAD"), "ref: refs/heads/x\n");
            File.WriteAllText(Path.Combine(at, "commondir"), "../..\n");
            MakeGitDir(Path.Combine(at, "modules", "sub"));
        }
        return gitDir;
    }

    [Theory]
    [InlineData("HEAD")]
    [InlineData("index")]
    [InlineData("ORIG_HEAD")]
    [InlineData("AUTO_MERGE")]
    [InlineData("COMMIT_EDITMSG")]
    [InlineData("FETCH_HEAD")]
    [InlineData("REBASE_HEAD")]
    [InlineData("MERGE_HEAD")]
    [InlineData("MERGE_MSG")]
    [InlineData("MERGE_LABELS")]
    [InlineData("CHERRY_PICK_HEAD")]
    [InlineData("BISECT_LOG")]
    [InlineData("BISECT_START")]
    [InlineData("BISECT_RESET_WHEN_FOUND")]
    [InlineData("index.stash.4242")]
    [InlineData("next-index-4242")]
    [InlineData("logs/HEAD")]
    [InlineData("refs/bisect/bad")]
    [InlineData("refs/worktree/x")]
    [InlineData("refs/rewritten/onto")]
    [InlineData("logs/refs/bisect/bad")]
    [InlineData("logs/refs/worktree/x")]
    [InlineData("rebase-merge/git-rebase-todo")]
    [InlineData("rebase-merge/head-name")]
    [InlineData("rebase-apply/0001")]
    [InlineData("sequencer/todo")]
    [InlineData("modules/sub/HEAD")]
    public void Allows_what_git_keeps_for_a_worktree_in_its_own_entry(string path)
    {
        using var t = new TempDir();
        var policy = Policy.ForGitDir(GitFilterTesting.Files, MakeWorktreeGitDir(t), ["wt"], mainWorktree: false);

        AssertAllowed(policy, "worktrees/wt/" + path);
        if (!path.Contains('/', StringComparison.Ordinal))
            AssertAllowed(policy, $"worktrees/wt/{path}.lock");
    }

    [Theory]
    [InlineData("commondir", false)]
    [InlineData("gitdir", false)]
    [InlineData("locked", false)]
    [InlineData("config.worktree", false)]
    [InlineData("config", false)]
    [InlineData("packed-refs", false)]
    [InlineData("shallow", false)]
    [InlineData("objects", true)]
    [InlineData("objects/ab/cdef", false)]
    [InlineData("hooks/post-checkout", false)]
    [InlineData("info/exclude", false)]
    [InlineData("refs/heads/main", false)]
    [InlineData("logs/refs/heads/main", false)]
    [InlineData("logs/HEAD", true)]
    [InlineData("modules/new", true)]
    [InlineData("modules/sub/hooks/pre-commit", false)]
    [InlineData("modules/sub/config", false)]
    [InlineData("refs/bisect/.git", false)]
    [InlineData("rebase-merge/objects", true)]
    [InlineData("ADD_EDIT.patch", false)]
    public void Refuses_what_ties_a_worktrees_entry_to_its_worktree_or_is_shared(string path, bool isDirectory)
    {
        using var t = new TempDir();
        var policy = Policy.ForGitDir(GitFilterTesting.Files, MakeWorktreeGitDir(t), ["wt"], mainWorktree: false);

        AssertRefused(policy, "worktrees/wt/" + path, isDirectory);
    }

    [Fact]
    public void Leaves_every_other_entry_and_the_rest_of_worktrees_read_only()
    {
        using var t = new TempDir();
        var policy = Policy.ForGitDir(GitFilterTesting.Files, MakeWorktreeGitDir(t), ["wt"], mainWorktree: true);

        foreach (var path in new[] { "HEAD", "index", "logs/HEAD", "refs/bisect/bad", "modules/sub/HEAD", "gitdir" })
            AssertRefused(policy, "worktrees/other/" + path);
        AssertRefused(policy, "worktrees", isDirectory: true);
        AssertRefused(policy, "worktrees/new", isDirectory: true);
        AssertRefused(policy, "worktrees/new/HEAD");
        AssertRefused(policy, "worktrees/wt", isDirectory: true);
        Assert.False(policy.CheckRemove("worktrees/wt", isDirectory: true).IsAllowed);
        Assert.False(policy.CheckRemove("worktrees/other", isDirectory: true).IsAllowed);
        Assert.False(policy.CheckRemove("worktrees/wt/HEAD", isDirectory: false).IsAllowed);
        Assert.False(policy.CheckRename("worktrees/wt", "worktrees/moved", isDirectory: true).IsAllowed);
        Assert.False(policy.CheckRename("worktrees/wt/HEAD", "worktrees/other/HEAD", isDirectory: false).IsAllowed);
        Assert.True(policy.CheckRename("worktrees/wt/HEAD.lock", "worktrees/wt/HEAD", isDirectory: false).IsAllowed);
        Assert.True(policy.CheckRemove("worktrees/wt/ORIG_HEAD", isDirectory: false).IsAllowed);
        // With no entry of its own, every entry is read-only.
        var none = GitFilterTesting.ForGitDir(Path.Combine(t.Path, ".git"));
        AssertRefused(none, "worktrees/wt/HEAD");
    }

    [Fact]
    public void Gives_a_writable_entrys_submodules_the_git_dir_rules_and_no_others()
    {
        using var t = new TempDir();
        var gitDir = MakeWorktreeGitDir(t);

        var shared = Policy.ForGitDir(GitFilterTesting.Files, gitDir, ["wt"], mainWorktree: false);
        var main = Policy.ForGitDir(GitFilterTesting.Files, gitDir, ["wt"], mainWorktree: true);

        Assert.Equal(["worktrees/wt/modules/sub"], shared.SubmoduleGitDirs);
        Assert.Equal(["worktrees/wt/modules/sub", "modules/main-sub"], main.SubmoduleGitDirs);
        Assert.Equal(["", "worktrees/wt/modules/sub", "worktrees/wt"], shared.GitDirs);
        var head = shared.Check("worktrees/wt/modules/sub/HEAD", isDirectory: false);
        Assert.Equal(("worktrees/wt/modules/sub", "HEAD", true), (head.GitDir, head.InGitDir, head.HasContentRule));
        AssertRefused(shared, "worktrees/wt/modules/sub/config");
        AssertRefused(shared, "modules/main-sub/HEAD");
        AssertAllowed(main, "modules/main-sub/HEAD");
        var index = shared.Check("worktrees/wt/index", isDirectory: false);
        Assert.Equal(("worktrees/wt", "index", true), (index.GitDir, index.InGitDir, index.IsIndex));
    }

    [Theory]
    [InlineData("objects/ab/cdef", false)]
    [InlineData("objects/pack/pack-1.pack", false)]
    [InlineData("refs/heads/main", false)]
    [InlineData("refs/tags/v1", false)]
    [InlineData("refs/stash", false)]
    [InlineData("logs/refs/heads/main", false)]
    [InlineData("logs/refs/stash", false)]
    [InlineData("logs/refs/.tmp-renamed-log", false)]
    [InlineData("logs/refs", true)]
    [InlineData("refs/b\u00EFsect/x", false)]
    [InlineData("packed-refs", false)]
    [InlineData("packed-refs.lock", false)]
    [InlineData("gc.pid", false)]
    [InlineData("shallow.lock", false)]
    [InlineData("rr-cache/abc/preimage", false)]
    [InlineData("info/refs", false)]
    [InlineData("objects", true)]
    [InlineData("refs/heads", true)]
    public void Allows_what_all_worktrees_share_in_a_common_dir_served_without_its_main_worktree(
        string path, bool isDirectory)
    {
        using var t = new TempDir();
        var policy = Policy.ForGitDir(GitFilterTesting.Files, MakeWorktreeGitDir(t), ["wt"], mainWorktree: false);

        AssertAllowed(policy, path, isDirectory);
    }

    [Theory]
    [InlineData("HEAD", false)]
    [InlineData("HEAD.lock", false)]
    [InlineData("index", false)]
    [InlineData("index.lock", false)]
    [InlineData("ORIG_HEAD", false)]
    [InlineData("FETCH_HEAD", false)]
    [InlineData("COMMIT_EDITMSG", false)]
    [InlineData("BISECT_LOG", false)]
    [InlineData("gc.log", false)]
    [InlineData("index.stash.42", false)]
    [InlineData("logs/HEAD", false)]
    [InlineData("logs/head", false)]
    [InlineData("refs/bisect/bad", false)]
    [InlineData("refs/BISECT/bad", false)]
    [InlineData("refs/worktree/x", false)]
    [InlineData("refs/rewritten/onto", false)]
    [InlineData("logs/refs/bisect/bad", false)]
    [InlineData("logs/HEAD.lock", false)]
    [InlineData("logs/hEaD", false)]
    [InlineData("logs/Refs/bisect/bad", false)]
    [InlineData("logs/REFS/worktree/x", false)]
    [InlineData("logs/Refs", true)]
    [InlineData("logs/other", false)]
    [InlineData("refs/bi\u017Fect/x", false)]
    [InlineData("refs/wor\u212Atree/x", false)]
    [InlineData("refs/REWRITTEN/onto", false)]
    [InlineData("refs/bisect\u200C/x", false)]
    [InlineData("refs/\uFEFFworktree/x", false)]
    [InlineData("logs/refs/bi\u017Fect/bad", false)]
    [InlineData("logs/refs/wor\u212Atree/x", false)]
    [InlineData("logs/refs/Rewritten\u200D/onto", false)]
    [InlineData("rebase-merge/git-rebase-todo", false)]
    [InlineData("rebase-merge", true)]
    [InlineData("sequencer/todo", false)]
    [InlineData("NOTES_MERGE_WORKTREE/x", false)]
    [InlineData("modules/main-sub/HEAD", false)]
    [InlineData("config", false)]
    public void Refuses_the_main_worktrees_own_state_in_a_common_dir_served_without_it(string path, bool isDirectory)
    {
        using var t = new TempDir();
        var gitDir = MakeWorktreeGitDir(t);
        var policy = Policy.ForGitDir(GitFilterTesting.Files, gitDir, ["wt"], mainWorktree: false);

        AssertRefused(policy, path, isDirectory);
        // A session with the main worktree may change what's its own.
        var main = Policy.ForGitDir(GitFilterTesting.Files, gitDir, ["wt"], mainWorktree: true);
        if (path is not ("config" or "logs/head" or "refs/BISECT/bad"))
            AssertAllowed(main, path, isDirectory);
    }

    [Fact]
    public void Serves_an_entrys_files_from_snapshots_with_its_common_dirs_object_format()
    {
        using var t = new TempDir();
        var policy = Policy.ForGitDir(GitFilterTesting.Files, MakeWorktreeGitDir(t), ["wt"], mainWorktree: false);

        Assert.True(policy.TryGetSnapshotPath("worktrees/wt/index", out var index));
        Assert.Equal(new SnapshotPath("worktrees/wt", SnapshotKind.Index), index);
        Assert.True(policy.TryGetSnapshotPath("worktrees/other/HEAD", out var head));
        Assert.Equal(new SnapshotPath("worktrees/other", SnapshotKind.Ref), head);
        Assert.True(policy.TryGetSnapshotPath("worktrees/wt/refs/bisect/bad", out _));
        Assert.False(policy.TryGetSnapshotPath("worktrees/wt/gitdir", out _));
        Assert.Equal("", Policy.ConfigDirOf("worktrees/wt"));
        Assert.Equal("worktrees/wt/modules/sub", Policy.ConfigDirOf("worktrees/wt/modules/sub"));
        Assert.Equal("modules/a", Policy.ConfigDirOf("modules/a"));
    }

    [Theory]
    [InlineData(".git")]
    [InlineData(".GIT")]
    [InlineData(".Git")]
    [InlineData(".git.")]
    [InlineData(".git ")]
    [InlineData("git~1")]
    [InlineData("GIT~1")]
    [InlineData(".g‌it")]
    [InlineData("﻿.git")]
    [InlineData(".git‏")]
    public void Refuses_every_spelling_of_dot_git_at_any_depth_in_a_working_tree(string name)
    {
        var policy = Policy.ForWorkingTree();
        foreach (var path in new[] { name, $"deep/{name}", $"a/b/c/{name}", $"{name}/config", $"{name}/hooks/x" })
        {
            AssertRefused(policy, path);
            AssertRefused(policy, path, isDirectory: true);
            Assert.False(policy.CheckSymlink(path).IsAllowed);
        }
        Assert.False(policy.CheckRename(name, "gitfile", isDirectory: false).IsAllowed);
        Assert.False(policy.CheckRename("gitfile", $"x/{name}", isDirectory: false).IsAllowed);
    }

    [Theory]
    [InlineData("README")]
    [InlineData("config")]
    [InlineData("hooks/post-checkout")]
    [InlineData(".gitignore")]
    [InlineData(".gitmodules")]
    [InlineData(".github/workflows/ci.yml")]
    [InlineData("a/.git-blame-ignore-revs")]
    [InlineData("git~2")]
    [InlineData("café/ſtrategy")]
    [InlineData(".nfs0123456789abcdef0000002a")]
    public void Allows_everything_else_in_a_working_tree(string path)
    {
        var policy = Policy.ForWorkingTree();
        var check = policy.Check(path, isDirectory: false);
        Assert.True(check.IsAllowed, check.Refusal);
        Assert.Null(check.GitDir);
        Assert.Equal(path, check.InGitDir);
        Assert.False(check.IsIndex || check.HasContentRule || check.IsInObjects);
        AssertAllowed(policy, path, isDirectory: true);
        Assert.True(policy.CheckSymlink(path).IsAllowed);
        Assert.True(policy.CheckRename(path, path + "2", isDirectory: true).IsAllowed);
        Assert.False(Policy.CheckHardLink(path, path + "2").IsAllowed);
    }

    [Fact]
    public void Allows_the_working_tree_root() => AssertAllowed(Policy.ForWorkingTree(), "", isDirectory: true);

    /// <summary>
    /// Runs everyday Git in a repo with a submodule and a local remote, and checks that the policy made at the start
    /// allows every path Git created, changed, renamed or removed under .git.
    /// </summary>
    /// <remarks>
    /// A watcher catches short-lived names such as locks and temporary files where the platform reports them, and a
    /// listing after each step catches the rest.
    /// </remarks>
    [Fact]
    public void Allows_every_path_everyday_git_touches()
    {
        using var t = new TempDir();
        var origin = Git.Repo(t.Sub("origin"));
        var subSource = Git.Repo(t.Sub("subsrc"));
        var repo = t.Sub("repo");
        Git.Run(t.Path, "clone", "-q", origin, repo);
        Git.Run(repo, "-c", "protocol.file.allow=always", "submodule", "add", "-q", subSource, "sub");
        Git.Run(repo, "commit", "-q", "-m", "sub");
        Git.Run(repo, "config", "rerere.enabled", "true");
        var gitDir = Path.Combine(repo, ".git");
        var policy = GitFilterTesting.ForGitDir(gitDir);
        Assert.Equal(["modules/sub"], policy.SubmoduleGitDirs);

        using var touched = new GitDirRecorder(gitDir);
        void Step(Action action)
        {
            action();
            touched.List();
        }
        void Write(string file, string text) => File.WriteAllText(Path.Combine(repo, file), text);
        bool Fails(params string[] args)
        {
            try
            {
                Git.Run(repo, args);
                return false;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }

        touched.Start();
        Step(() =>
        {
            Write("a.txt", "one\n");
            Git.Run(repo, "add", "a.txt");
            Git.Run(repo, "commit", "-q", "-m", "one");
        });
        Step(() =>
        {
            Git.Run(repo, "switch", "-q", "-c", "feature");
            Write("f.txt", "f\n");
            Git.Run(repo, "add", "f.txt");
            Git.Run(repo, "commit", "-q", "-m", "feature");
            Git.Run(repo, "branch", "-m", "feature", "topic");
            Git.Run(repo, "switch", "-q", "main");
            Git.Run(repo, "merge", "-q", "--no-ff", "-m", "merge", "topic");
            Git.Run(repo, "branch", "café");
            Git.Run(repo, "tag", "-a", "v1", "-m", "v1");
            Git.Run(repo, "notes", "add", "-m", "note");
        });
        Step(() =>
        {
            Write("a.txt", "partial\n");
            Write("b.txt", "b\n");
            Git.Run(repo, "add", "b.txt");
            Git.Run(repo, "commit", "-q", "-m", "partial", "a.txt");
            Git.Run(repo, "tag", "partial");
            Git.Run(repo, "commit", "-q", "-m", "b");
        });
        Step(() =>
        {
            Git.Run(repo, "switch", "-q", "-c", "side", "HEAD~2");
            Write("a.txt", "side\n");
            Git.Run(repo, "commit", "-q", "-a", "-m", "side a");
            Write("c.txt", "c\n");
            Git.Run(repo, "add", "c.txt");
            Git.Run(repo, "commit", "-q", "-m", "side c");
            Git.Run(repo, "switch", "-q", "main");
            Assert.True(Fails("cherry-pick", "side~1"));
            Write("a.txt", "resolved\n");
            Git.Run(repo, "add", "a.txt");
            Git.Run(repo, "-c", "core.editor=true", "cherry-pick", "--continue");
            Assert.True(Fails("cherry-pick", "side~1", "side"));
            Git.Run(repo, "cherry-pick", "--abort");
            Assert.True(Fails("revert", "--no-edit", "partial"));
            Git.Run(repo, "revert", "--abort");
            Assert.True(Fails("merge", "side"));
            Git.Run(repo, "merge", "--abort");
        });
        Step(() =>
        {
            Git.Run(repo, "-c", $"sequence.editor={BreakFirst}", "rebase", "-q", "-i", "HEAD~2");
            Git.Run(repo, "rebase", "--continue");
            Git.Run(repo, "switch", "-q", "-c", "rb", "topic");
            Git.Run(repo, "rebase", "-q", "main");
            Git.Run(repo, "switch", "-q", "main");
        });
        Step(() =>
        {
            Git.Run(repo, "switch", "-q", "-c", "mail", "HEAD~1");
            Write("m.txt", "m\n");
            Git.Run(repo, "add", "m.txt");
            Git.Run(repo, "commit", "-q", "-m", "mail");
            var patches = t.Sub("patches");
            Git.Run(repo, "format-patch", "-q", "-o", patches, "-1");
            Git.Run(repo, "switch", "-q", "main");
            Git.Run(repo, ["am", "-q", "--whitespace=fix", .. Directory.GetFiles(patches)]);
            Write("m.txt", "conflict\n");
            Git.Run(repo, "add", "m.txt");
            Git.Run(repo, "commit", "-q", "-m", "conflict");
            Assert.True(Fails(["am", "-q", "--3way", .. Directory.GetFiles(patches)]));
            Git.Run(repo, "am", "--abort");
        });
        Step(() =>
        {
            Write("a.txt", "stashed\n");
            Write("u.txt", "untracked\n");
            Git.Run(repo, "stash", "push", "-q", "-u");
            Git.Run(repo, "stash", "pop", "-q");
            Git.Run(repo, "stash", "push", "-q", "--", "a.txt");
            Git.Run(repo, "stash", "drop", "-q");
            Git.Run(repo, "switch", "-q", "-c", "auto");
            Write("d.txt", "d\n");
            Git.Run(repo, "add", "d.txt");
            Git.Run(repo, "commit", "-q", "-m", "d");
            Git.Run(repo, "switch", "-q", "main");
            Write("a.txt", "autostash\n");
            Git.Run(repo, "merge", "-q", "--autostash", "--no-ff", "--no-edit", "auto");
            Git.Run(repo, "checkout", "-q", "--", "a.txt");
            Git.Run(repo, "clean", "-q", "-f");
        });
        Step(() =>
        {
            Write(Path.Combine("..", "origin", "o.txt"), "o\n");
            Git.Run(origin, "add", "o.txt");
            Git.Run(origin, "commit", "-q", "-m", "o");
            Git.Run(origin, "tag", "t1");
            Git.Run(repo, "fetch", "-q", "--prune", "--tags", "origin");
            Git.Run(repo, "pull", "-q", "--no-rebase", "--no-edit", "origin", "main");
        });
        Step(() =>
        {
            Write(Path.Combine("sub", "s.txt"), "s\n");
            Git.Run(Path.Combine(repo, "sub"), "add", "s.txt");
            Git.Run(Path.Combine(repo, "sub"), "commit", "-q", "-m", "sub change");
            Git.Run(Path.Combine(repo, "sub"), "gc", "-q");
            Git.Run(repo, "add", "sub");
            Git.Run(repo, "commit", "-q", "-m", "bump sub");
        });
        Step(() =>
        {
            Git.Run(repo, "bisect", "start", "HEAD", "HEAD~3");
            Git.Run(repo, "bisect", "good");
            Git.Run(repo, "bisect", "reset");
            Git.Run(repo, "bisect", "start", "HEAD", "HEAD~3");
            Git.Run(repo, "bisect", "run", "true");
            Git.Run(repo, "bisect", "reset");
        });
        Step(() =>
        {
            Git.Run(repo, "pack-refs", "--all");
            Git.Run(repo, "reflog", "expire", "--expire=now", "--all");
            Git.Run(repo, "gc", "-q");
            Git.Run(repo, "repack", "-q", "-a", "-d", "--write-bitmap-index");
            Git.Run(repo, "gc", "-q", "--cruft", "--prune=now");
            Git.Run(repo, "commit-graph", "write", "--reachable", "--split");
            Git.Run(repo, "multi-pack-index", "write");
            Git.Run(repo, "update-server-info");
            Git.Run(repo, "rerere", "gc");
            Git.Run(repo, "fsck", "--no-progress");
        });
        touched.Stop();

        // Git's branch -m rewrites config even when the branch has no settings, and config stays refused: the
        // rename still happens, and Git reports that it couldn't update the config.
        var refused = touched.Refusals(policy)
            .Where(refusal => !refusal.StartsWith("config", StringComparison.Ordinal)
                && !refusal.StartsWith("rename config.lock -> config:", StringComparison.Ordinal))
            .ToList();
        Assert.True(refused.Count == 0, "Git touched paths the policy refuses:\n" + string.Join('\n', refused));
        Assert.Contains("index", touched.Paths);
        Assert.Contains("modules/sub/index", touched.Paths);
        Assert.Contains("refs/heads/café", touched.Paths);
    }

    /// <summary>Runs Git making, deepening, collecting and ending a shallow clone over file://.</summary>
    [Fact]
    public void Allows_every_path_shallow_git_touches()
    {
        using var t = new TempDir();
        var origin = Git.Repo(t.Sub("origin"));
        for (var i = 0; i < 3; i++)
            Git.Run(origin, "commit", "-q", "--allow-empty", "-m", $"c{i}");
        var repo = Git.Repo(t.Sub("repo"));
        var url = "file://" + origin;
        var gitDir = Path.Combine(repo, ".git");
        var policy = GitFilterTesting.ForGitDir(gitDir);

        using var touched = new GitDirRecorder(gitDir);
        touched.Start();
        Git.Run(repo, "fetch", "-q", "--depth", "1", url, "+main:refs/remotes/origin/main");
        Assert.True(File.Exists(Path.Combine(gitDir, "shallow")));
        touched.List();
        Git.Run(origin, "commit", "-q", "--allow-empty", "-m", "c3");
        Git.Run(repo, "fetch", "-q", "--depth", "1", url, "+main:refs/remotes/origin/main");
        Git.Run(repo, "fetch", "-q", "--deepen", "1", url, "+main:refs/remotes/origin/main");
        touched.List();
        Git.Run(repo, "gc", "-q");
        Git.Run(repo, "gc", "-q", "--prune=now");
        touched.List();
        Git.Run(repo, "fetch", "-q", "--unshallow", url, "+main:refs/remotes/origin/main");
        Assert.False(File.Exists(Path.Combine(gitDir, "shallow")));
        touched.List();
        touched.Stop();

        var refused = touched.Refusals(policy);
        Assert.True(refused.Count == 0, "Git touched paths the policy refuses:\n" + string.Join('\n', refused));
        Assert.Contains("shallow", touched.Paths);
    }

    /// <summary>Runs Git's notes editor and a notes merge with conflicts.</summary>
    [Fact]
    public void Allows_every_path_notes_editing_touch()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\n");
        Git.Run(repo, "add", "a.txt");
        Git.Run(repo, "commit", "-q", "-m", "a");
        var gitDir = Path.Combine(repo, ".git");
        var policy = GitFilterTesting.ForGitDir(gitDir);

        using var touched = new GitDirRecorder(gitDir);
        touched.Start();
        // An editor that leaves the template makes no note, but Git still writes the file for it.
        Git.Run(repo, "-c", "core.editor=true", "notes", "add");
        Git.Run(repo, "notes", "add", "-m", "ours");
        touched.List();
        Git.Run(repo, "notes", "--ref", "other", "add", "-m", "theirs");
        Assert.True(GitFails(repo, "notes", "merge", "-q", "other"));
        touched.List();
        Git.Run(repo, "notes", "merge", "--abort");
        Assert.True(GitFails(repo, "notes", "merge", "-q", "other"));
        foreach (var note in Directory.GetFiles(Path.Combine(gitDir, "NOTES_MERGE_WORKTREE")))
            File.WriteAllText(note, "resolved\n");
        touched.List();
        Git.Run(repo, "notes", "merge", "-q", "--commit");
        touched.List();
        touched.Stop();

        var refused = touched.Refusals(policy);
        Assert.True(refused.Count == 0, "Git touched paths the policy refuses:\n" + string.Join('\n', refused));
        Assert.Contains("NOTES_EDITMSG", touched.Paths);
        Assert.Contains("NOTES_MERGE_PARTIAL", touched.Paths);
        Assert.Contains("NOTES_MERGE_REF", touched.Paths);
    }

    /// <summary>
    /// Runs everyday Git in a linked worktree whose common dir is served without its main worktree, and checks that
    /// the policy made at the start allows every path Git created, changed, renamed or removed in the common dir:
    /// what all worktrees share, and the worktree's own entry.
    /// </summary>
    [Fact]
    public void Allows_every_path_git_touches_from_a_linked_worktree()
    {
        using var t = new TempDir();
        var origin = Git.Repo(t.Sub("origin"));
        var main = t.Sub("main");
        Git.Run(t.Path, "clone", "-q", origin, main);
        Git.Run(main, "config", "rerere.enabled", "true");
        var repo = Path.Combine(t.Path, "wt");
        Git.Run(main, "worktree", "add", "-q", "-b", "work", repo);
        Git.Run(main, "worktree", "add", "-q", "--detach", Path.Combine(t.Path, "other"));
        var gitDir = Path.Combine(main, ".git");
        var policy = Policy.ForGitDir(GitFilterTesting.Files, gitDir, ["wt"], mainWorktree: false);

        using var touched = new GitDirRecorder(gitDir);
        void Step(Action action)
        {
            action();
            touched.List();
        }
        void Write(string file, string text) => File.WriteAllText(Path.Combine(repo, file), text);

        touched.Start();
        Step(() =>
        {
            Write("a.txt", "one\n");
            Git.Run(repo, "add", "a.txt");
            Git.Run(repo, "commit", "-q", "-m", "one");
            Git.Run(repo, "switch", "-q", "-c", "feature");
            Write("f.txt", "f\n");
            Git.Run(repo, "add", "f.txt");
            Git.Run(repo, "commit", "-q", "-m", "feature");
            Git.Run(repo, "switch", "-q", "work");
            Git.Run(repo, "merge", "-q", "--no-ff", "-m", "merge", "feature");
            Git.Run(repo, "tag", "-a", "v1", "-m", "v1");
        });
        Step(() =>
        {
            Git.Run(repo, "switch", "-q", "-c", "side", "HEAD~1");
            Write("a.txt", "side\n");
            Git.Run(repo, "commit", "-q", "-a", "-m", "side a");
            Git.Run(repo, "switch", "-q", "work");
            Write("a.txt", "work\n");
            Git.Run(repo, "commit", "-q", "-a", "-m", "work a");
            Assert.True(GitFails(repo, "cherry-pick", "side"));
            Git.Run(repo, "cherry-pick", "--abort");
            Assert.True(GitFails(repo, "merge", "side"));
            Git.Run(repo, "merge", "--abort");
        });
        Step(() =>
        {
            Git.Run(repo, "-c", $"sequence.editor={BreakFirst}", "rebase", "-q", "-i", "HEAD~2");
            Git.Run(repo, "rebase", "--continue");
            Git.Run(repo, "switch", "-q", "-c", "rb", "feature");
            Git.Run(repo, "rebase", "-q", "work");
            Git.Run(repo, "switch", "-q", "work");
        });
        Step(() =>
        {
            Write("a.txt", "stashed\n");
            Write("u.txt", "untracked\n");
            Git.Run(repo, "stash", "push", "-q", "-u");
            Git.Run(repo, "stash", "pop", "-q");
            Git.Run(repo, "stash", "push", "-q", "--", "a.txt");
            Git.Run(repo, "stash", "drop", "-q");
            Write("b.txt", "b\n");
            Git.Run(repo, "add", "b.txt");
            Write("a.txt", "partial\n");
            Git.Run(repo, "commit", "-q", "-m", "partial", "a.txt");
            Git.Run(repo, "commit", "-q", "-m", "b");
            Git.Run(repo, "clean", "-q", "-f");
        });
        Step(() =>
        {
            File.WriteAllText(Path.Combine(origin, "o.txt"), "o\n");
            Git.Run(origin, "add", "o.txt");
            Git.Run(origin, "commit", "-q", "-m", "o");
            Git.Run(repo, "fetch", "-q", "--prune", "origin");
            Git.Run(repo, "pull", "-q", "--no-rebase", "--no-edit", "origin", "main");
        });
        Step(() =>
        {
            Git.Run(repo, "bisect", "start", "HEAD", "HEAD~3");
            Git.Run(repo, "bisect", "good");
            Git.Run(repo, "bisect", "reset");
            Git.Run(repo, "bisect", "start", "HEAD", "HEAD~3");
            Git.Run(repo, "bisect", "run", "true");
            Git.Run(repo, "bisect", "reset");
        });
        Step(() =>
        {
            Git.Run(repo, "pack-refs", "--all");
            Git.Run(repo, "repack", "-q", "-a", "-d");
            Git.Run(repo, "update-server-info");
            Git.Run(repo, "fsck", "--no-progress");
        });
        touched.Stop();

        var refused = touched.Refusals(policy);
        Assert.True(refused.Count == 0, "Git touched paths the policy refuses:\n" + string.Join('\n', refused));
        Assert.Contains("worktrees/wt/index", touched.Paths);
        Assert.Contains("worktrees/wt/logs/HEAD", touched.Paths);
        Assert.Contains("refs/heads/work", touched.Paths);
        Assert.DoesNotContain(touched.Paths, path => path.StartsWith("worktrees/other/", StringComparison.Ordinal));
    }

    private static bool GitFails(string repo, params string[] args)
    {
        try
        {
            Git.Run(repo, args);
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>Collects the paths Git touches in a git dir, relative to it.</summary>
    private sealed class GitDirRecorder(string gitDir) : IDisposable
    {
        private readonly Lock _lock = new();
        private readonly HashSet<string> _paths = new(StringComparer.Ordinal);
        private readonly HashSet<string> _directories = new(StringComparer.Ordinal);
        private readonly List<(string From, string To)> _renames = [];
        private readonly Dictionary<string, (DateTime Modified, long Size)> _start = new(StringComparer.Ordinal);
        private readonly string _sentinel = "pen-test-sentinel-" + Guid.NewGuid().ToString("N");
        private readonly ManualResetEventSlim _sentinelSeen = new();
        private readonly string _startSentinel = "pen-test-start-" + Guid.NewGuid().ToString("N");
        private readonly ManualResetEventSlim _startSeen = new();
        private FileSystemWatcher? _watcher;

        public IReadOnlySet<string> Paths => _paths;

        public void Start()
        {
            foreach (var (path, state) in Listing())
                _start[path] = state;
            _watcher = new FileSystemWatcher(gitDir)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                    | NotifyFilters.Size | NotifyFilters.Attributes,
                InternalBufferSize = 1 << 16,
            };
            _watcher.Created += (_, e) => Record(e.FullPath);
            _watcher.Changed += (_, e) => Record(e.FullPath);
            _watcher.Deleted += (_, e) => Record(e.FullPath);
            _watcher.Renamed += (_, e) =>
            {
                Record(e.OldFullPath);
                Record(e.FullPath);
                // On macOS a path's events can keep the rename flag of an earlier rename, and .NET pairs two adjacent
                // events into a rename, so two events for one path come out as a rename onto itself, which moves
                // nothing (Git's log files, which it only appends to, show up so too). The path is still checked.
                if (e.OldFullPath == e.FullPath || Relative(e.OldFullPath) == _startSentinel
                    || Relative(e.FullPath) == _startSentinel)
                {
                    return;
                }
                lock (_lock)
                    _renames.Add((Relative(e.OldFullPath), Relative(e.FullPath)));
            };
            _watcher.EnableRaisingEvents = true;
            // On macOS the watcher can deliver events from just before it started, such as setting up the repo.
            // They come before the start sentinel's, so what's recorded until it's seen is dropped.
            var startSentinel = Path.Combine(gitDir, _startSentinel);
            File.WriteAllText(startSentinel, "");
            AwaitSeen(startSentinel, _startSeen);
            lock (_lock)
            {
                _paths.Clear();
                _renames.Clear();
            }
            File.Delete(startSentinel);
        }

        /// <summary>Records what's in the git dir now that wasn't there at the start, or has changed since.</summary>
        public void List()
        {
            foreach (var (path, state) in Listing())
            {
                if (!_start.TryGetValue(path, out var before) || before != state)
                {
                    lock (_lock)
                        _paths.Add(path);
                }
            }
        }

        /// <summary>Waits for the watcher to catch up, then stops it.</summary>
        public void Stop()
        {
            var sentinel = Path.Combine(gitDir, _sentinel);
            File.WriteAllText(sentinel, "");
            AwaitSeen(sentinel, _sentinelSeen);
            _watcher?.Dispose();
            _watcher = null;
            File.Delete(Path.Combine(gitDir, _sentinel));
            lock (_lock)
            {
                _paths.Remove(_sentinel);
                _renames.RemoveAll(rename => rename.From == _sentinel || rename.To == _sentinel);
            }
        }

        /// <summary>Waits for the watcher to report a sentinel, writing it again each second: a loaded machine can
        /// delay or coalesce events, and moving on without the sentinel would take what's missing for what Git
        /// didn't touch.</summary>
        private static void AwaitSeen(string sentinel, ManualResetEventSlim seen)
        {
            var waited = Stopwatch.StartNew();
            while (!seen.Wait(TimeSpan.FromSeconds(1)))
            {
                Assert.True(waited.Elapsed < TimeSpan.FromMinutes(1), $"never saw {Path.GetFileName(sentinel)}");
                File.WriteAllText(sentinel, waited.ElapsedTicks.ToString());
            }
        }

        /// <summary>Checks every path recorded, and each rename the watcher paired, against the policy.</summary>
        public List<string> Refusals(Policy policy)
        {
            List<string> refused = [];
            lock (_lock)
            {
                foreach (var path in _paths.Order(StringComparer.Ordinal))
                {
                    var isDirectory = IsDirectory(path);
                    var check = policy.Check(path, isDirectory);
                    if (!check.IsAllowed)
                        refused.Add($"{path}{(isDirectory ? "/" : "")}: {check.Refusal}");
                }
                foreach (var (from, to) in _renames)
                {
                    var check = policy.CheckRename(from, to, IsDirectory(from) || IsDirectory(to));
                    if (!check.IsAllowed)
                        refused.Add($"rename {from} -> {to}: {check.Refusal}");
                }
            }
            return refused.Distinct().ToList();
        }

        public void Dispose()
        {
            _watcher?.Dispose();
            _sentinelSeen.Dispose();
            _startSeen.Dispose();
        }

        /// <summary>
        /// Tells whether a path was a directory: seen as one, or holding another path. A short-lived empty directory
        /// would be taken for a file, which only makes the check stricter.
        /// </summary>
        private bool IsDirectory(string path) =>
            _directories.Contains(path) || _paths.Any(other => other.StartsWith(path + "/", StringComparison.Ordinal));

        private void Record(string fullPath)
        {
            var path = Relative(fullPath);
            if (path == _startSentinel)
            {
                _startSeen.Set();
                return;
            }
            if (path == _sentinel)
                _sentinelSeen.Set();
            if (path.Length == 0)
                return;
            lock (_lock)
            {
                _paths.Add(path);
                if (Directory.Exists(fullPath))
                    _directories.Add(path);
            }
        }

        private string Relative(string fullPath)
        {
            var path = Path.GetRelativePath(gitDir, fullPath);
            return path == "." ? "" : path;
        }

        private IEnumerable<(string Path, (DateTime Modified, long Size) State)> Listing()
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
            foreach (var entry in new DirectoryInfo(gitDir).EnumerateFileSystemInfos("*", options))
            {
                var path = Relative(entry.FullName);
                if (entry is DirectoryInfo)
                {
                    lock (_lock)
                        _directories.Add(path);
                    yield return (path, (default, 0));
                }
                else
                {
                    yield return (path, (entry.LastWriteTimeUtc, ((FileInfo)entry).Length));
                }
            }
        }
    }
}
