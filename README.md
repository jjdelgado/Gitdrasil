# Gitdrasil

Desktop app to see and update many git repositories at once. .NET 10 + Avalonia; uses the installed `git`,
so credentials (Windows Credential Manager through Git Credential Manager, SSH, ...) and any host work as they do on the command line.

## Use

- Type or browse to a folder. Repositories up to 2 levels deep are listed (see Preferences).
- Star a repository to move it to Favourites.
- Select with the checkboxes, a group's checkbox, Ctrl/Shift+click, or click a branch label to select every repo on that branch.
- Fetch / Pull / Update master act on the selection, or on everything listed when nothing is selected.
- Double-click a row for a console, or for its folder: choose in Preferences. Right-click offers both.
- New branch creates a branch in the selected repositories, from each one's current commit.
- `PR #12 → develop` marks a repository whose current branch has an open pull request; click to open it. `2 other PRs` are
  pull requests from other branches, `PR ?` means it could not be checked (the tooltip says why).
  Target branches are set in Preferences.
- Expand a row (▶) and double-click a branch to check it out.
- Repositories on the same branch share a colour; grey means only one repository is on that branch.

## Behaviour worth knowing

- Pull is fetch + fast-forward only. A diverged branch is marked failed and left as it was.
- Update master skips a repository that has uncommitted changes on another branch, a merge/rebase in progress,
  or detached commits that are on no branch. Untracked files do not block it.
- Bulk operations suppress sign-in windows, then retry the repositories that need one, asking once per account.
- Pull requests are read from GitHub and Azure DevOps with the sign-in saved in git's credential helper. It is requested
  without prompting, kept in memory only, and sent only to the provider it belongs to, over HTTPS.
- Git is detected. Preferences accepts another executable or installation folder; a wrong one is reported, not ignored.
- Cancel stops fetches at once but lets a running checkout or merge finish.

Settings are in `%APPDATA%/Gitdrasil/settings.json` (`~/.config/Gitdrasil` on Linux, `~/Library/Application Support/Gitdrasil` on macOS).

## Build

    dotnet test
    dotnet publish src/Gitdrasil.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/win-x64

Use `linux-x64`, `osx-arm64` or `osx-x64` for the other systems.
