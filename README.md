# Gitdrasil

Desktop app to see and update many git repositories at once. .NET 10 + Avalonia; uses the installed `git`,
so credentials (Windows Credential Manager through Git Credential Manager, SSH, ...) and any host work as they do on the command line.

## Use

- The drop-down at the top chooses what is listed. *Open folder…* lists the repositories in a folder, up to 2 levels deep
  (see Preferences), or a single repository. A *project* is a named set of folders and repositories: create one with
  *New project…*, or turn the open folder into one with *Save as project…*. Its dialog lists the repositories of each folder;
  untick those to leave out. Repositories added to the folders later are included by themselves.
- A project can have a rule for commit messages: a regular expression that the first line has to start with, where `{branch}`
  is the branch name without its prefix. With `{branch}: .+`, messages on `feature/ABC-12` start with `ABC-12: `. The commit box
  says when a message does not follow the rule and can fill in the start, and committing it anyway asks first.
- *Clone…* takes an address (or a copied `git clone` command) and a target folder, the open one or one of
  the project's unless you choose another, and then lists the repository. If the target is somewhere else, it offers to add
  the repository to the project, or to open that folder instead.
- Star a repository to move it to Favourites.
- Select with the checkboxes, a group's checkbox, Ctrl/Shift+click, or by searching and ticking the group's checkbox.
- Search for a branch to list every repository that has it, local or on the remote (as of the last fetch). The repositories
  on it come first; the others say which branch they have. Click a branch label to search for that branch, again to stop.
- Fetch / Pull / Update master act on the selection, or on everything listed when nothing is selected.
- Preferences is a window of its own, with sections, that can stay open. Changes apply straight away. Its Projects section
  edits any project without opening it.
- Double-click a row for a console, or for its folder: choose in Preferences. Right-click offers both.
- New branch creates a branch in the selected repositories, from each one's current commit.
- `PR #12 → develop` marks a repository whose current branch has an open pull request; click to open it. `2 other PRs` are
  pull requests from other branches, `PR ?` means it could not be checked (the tooltip says why).
  Target branches are set in Preferences.
- Expand a row (▶) to work in that repository:
  - Left: local branches (open) and remote branches (closed). Double-click one to check it out, or right-click it to
    check it out or merge it into the current branch (after asking; nothing is pushed, and when a merge conflicts you choose to resolve it or undo it).
    On a known service the menu also opens the branch's page (*Open in GitHub*, …): a local branch where it is pushed,
    a remote branch on its own remote. The repository's right-click menu has the same item, for the current branch
    (or the repository's page when the branch is not pushed).
    Below them, stashes and tags: click one to see its changes on the right. `+` stashes the changes (new files
    included unless unticked) or tags the current commit (annotated when given a message). Right-click a stash to pop,
    apply or drop it, and a tag to push, copy or delete it; deleting a tag keeps the copy already pushed.
  - Middle, *History* tab: the commits of this branch, of the main branch, or of all branches (each labelled with its
    branch, outlined on the branch's latest commit). Click a commit to open it: its message, branches and files, with
    all its changes on the right; click a file for just that file. The latest 500 commits are listed.
  - Middle, *Changes* tab: staged and unstaged files. Double-click a file to move it to the other list; Ctrl/Shift+click selects several.
    Right-click offers stage/add, unstage, discard, open in the editor, open the file location, copy the path,
    add to `.gitignore`, stop tracking, and remove.
  - Right: the changes in the selected file. Each chunk of a modified file has its own buttons: *Stage chunk* and
    *Revert chunk…* (after asking) for changes that are not staged, *Unstage chunk* for staged ones.
    Drag over lines, or Shift/Ctrl+click them, and copy with Ctrl+C or a right-click: the code only, without markers and
    line numbers. This works in the history, stashes and tags too.
  - Conflicts: a conflicted file is marked `!`. *Open in merge tool* opens it with both versions, and *Mark as resolved*
    stages it once you are done (it asks first if conflict markers are still in the file). While a merge is unfinished, a bar offers
    *Finish merge*, which commits it with the message in the commit box or git's default one, and *Abort merge…*.
  - Bottom: commit message, then Commit, Commit & push, or Push (Ctrl+Enter commits). The first push of a branch sets its upstream.
    *Amend last commit* fills in the last message and replaces that commit instead (with any staged files). If a remote
    already has it, a warning says so, Commit & push is off (it would need a force push), and Amend asks first.
  - Drag the grip under the panels to make them taller or shorter; double-click it for the normal height. The height is
    remembered and is the same for every repository.
- Files open in the editor set in Preferences, or in VS Code when it is found, otherwise in the system's default app.
- The merge tool is set in Preferences, or detected: WinMerge, Meld, KDiff3, Beyond Compare, P4Merge or VS Code.
- Repositories on the same branch share a colour; grey means only one repository is on that branch.
- Every text box has a ✕ on the right while it has text, to empty it.

## Behaviour worth knowing

- Discard and remove ask first. Discarding in *Changes* keeps what is staged; in *Staged* the file goes back to the last commit.
- Chunk buttons act only on what is shown: if the file changed meanwhile, nothing happens and the changes are shown again.
  New, deleted and conflicted files, and files that are not UTF-8 text, are only staged or discarded as a whole.
- A file deleted or renamed on one side of a merge cannot be opened in a merge tool: mark it as resolved to keep it, or remove it.
- An unfinished rebase, cherry-pick or revert is shown, and its conflicts can be resolved, but it is continued or aborted in a console.
- Deleting a project, or removing a folder from it, touches nothing on disk. Favourites belong to the repository, so they are
  the same in every project. A project folder that is not there, such as one on a drive that is not connected, is reported and kept.
- The commit message rule leaves merges alone. One that uses `{branch}` does not apply when no branch is checked out.
- Merging always commits, with git's default message, even when the branch's `mergeOptions` setting says `--no-commit` or `--squash`.
- A clone has no time limit. Cancel removes what was copied so far. Submodules are not cloned.
- Pull is fetch + fast-forward only. A diverged branch is marked failed and left as it was.
- Purge fetches with prune, then deletes local branches whose remote branch is gone. It keeps the checked-out branch,
  main branches, and any branch with commits that are on no remote, unless they were fully pushed before the prune
  (the usual squash-merge-and-delete). Kept branches are listed on the row, which is marked skipped.
- Update master skips a repository that has uncommitted changes on another branch, a merge/rebase in progress,
  or detached commits that are on no branch. Untracked files do not block it.
- Bulk operations suppress sign-in windows, then retry the repositories that need one, asking once per account.
- Pull requests are read from GitHub and Azure DevOps with the sign-in saved in git's credential helper. It is requested
  without prompting, kept in memory only, and sent only to the provider it belongs to, over HTTPS.
- Expanding a repository shows where it lives (see [Supported services](#supported-services)).
- Preferences › Accounts picks the account per connection (Azure DevOps organisation or https host). The list starts
  with *Git decides*, then accounts already known from git settings, Git Credential Manager and remote URLs, then
  *Other account…* to type one. Only Gitdrasil's own git commands use the choice; git's settings are not changed.
- Git is detected. Preferences accepts another executable or installation folder; a wrong one is reported, not ignored.
- Cancel stops fetches at once but lets a running checkout or merge finish.

## Supported services

Fetch, pull, checkout and new branch work with any git remote. The service only changes what Gitdrasil can show.

| Service | Recognised hosts | Accounts listed from Git Credential Manager | Pull request badge |
|---|---|---|---|
| GitHub | `github.com`, `github.*` (Enterprise) | Yes | Yes |
| Azure DevOps | `dev.azure.com`, `*.visualstudio.com`, `ssh.dev.azure.com` | Yes, per organisation | Yes |
| GitLab | `gitlab.com`, `gitlab.*` (self-hosted) | No | No |
| Bitbucket | `bitbucket.org`, `bitbucket.*` (self-hosted) | No | No |
| Gitea / Forgejo | `codeberg.org`, `gitea.com`, `gitea.*`, `forgejo.*` | No | No |
| Other host | any https or SSH remote | No | No |
| Folder | a local path | — | No |

Every service in the table except *Other host* and *Folder* has branch pages, opened from the branch menu.

For every https service, the account list also includes user names from git settings (`credential.<url>.username`)
and from remote URLs (`https://me@host/...`), and *Other account…* accepts any name. SSH remotes sign in with keys,
so they have no account to choose (GitHub SSH remotes still use the GitHub account to read pull requests).

A service missing from this list is one line in `HostingProvider` ([RemoteInfo.cs](src/Gitdrasil.Core/RemoteInfo.cs)).

Settings are in `%APPDATA%/Gitdrasil/settings.json` (`~/.config/Gitdrasil` on Linux, `~/Library/Application Support/Gitdrasil` on macOS).

## Install

Download from [Releases](https://github.com/jjdelgado/Gitdrasil/releases):

> [!WARNING]
> **Windows warns when you run Gitdrasil for the first time**, because the builds are not code-signed yet.
> When *Windows protected your PC* appears, choose *More info → Run anyway*. If Smart App Control is on (Windows 11),
> it may block the app without offering that choice. Download only from this project's releases page; each release has a
> `SHA256SUMS.txt` to compare with `Get-FileHash <file>` in PowerShell.

- Windows: `…-win-x64-setup.exe` (installs for your user, no admin rights), or the portable zip.
- Linux: `sudo apt install ./gitdrasil_…_amd64.deb`, or unpack the tarball and run `Gitdrasil`.

## Updates

Gitdrasil checks this project's GitHub releases shortly after start and then every 6 hours. It contacts nothing else
and sends nothing but the request. Preferences › Updates sets what happens when a new version is out:

- *Off*: no checks; *Check now* still works.
- *Download only, install when I say* (default): the installer is downloaded and a bar offers *Install and restart*.
- *Install when Gitdrasil closes*: the downloaded installer runs silently when you close the app.

Only released versions are offered, unless *Include betas and release candidates* is ticked. A download must match
the release's `SHA256SUMS.txt`, or it is deleted. Only copies installed with the setup program update themselves; the
portable zip, the Linux packages and local builds only tell you a new version exists.

## Versions

Each pull request merged into `main` is released as the next patch: `v1.0.0`, `v1.0.1`, … The release line is
`GitdrasilRelease` in [Directory.Build.props](Directory.Build.props); set it to `1.1` or `2.0` to start a new one.

Betas and release candidates are made by hand, from any branch, for the next release: `1.0.5-beta.1`,
`1.0.5-rc.1`, `1.0.5-rc.2`, … They sort before `1.0.5` itself.

## Build

    dotnet test
    ./build/package-windows.ps1 -Version 1.0.0-dev -FileVersion 1.0.0.0   # needs Inno Setup 6, or add -NoInstaller
    ./build/package-linux.sh 1.0.0-dev 1.0.0.0                             # on Linux, needs dpkg-deb

Packages land in `dist/`.

## Continuous integration

- **CI** ([ci.yml](.github/workflows/ci.yml)): builds and tests on Windows and Linux for every pull request.
  Protect `main` by requiring *Test (windows-latest)* and *Test (ubuntu-latest)*.
- **Release** ([release.yml](.github/workflows/release.yml)): when a pull request is merged into `main`, runs the
  tests, builds the Windows installer and Linux packages, tags the merge commit `v1.0.N` and publishes the release.
  Its page starts with [release-notes.md](build/release-notes.md), followed by the list of changes.
  For a beta or release candidate, open *Actions → Release → Run workflow*, pick the branch and `beta` or `rc`: it
  is tagged and published as a pre-release. Pick `none` for packages kept only as artifacts of that run (90 days).
