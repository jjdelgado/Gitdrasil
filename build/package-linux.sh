#!/usr/bin/env bash
# Builds dist/gitdrasil_<version>_amd64.deb and dist/Gitdrasil-<version>-linux-x64.tar.gz.
# Usage: ./build/package-linux.sh 0.1.7-beta 0.1.7.0      (needs the .NET 10 SDK and dpkg-deb)
set -euo pipefail
version=$1
file_version=$2
root=$(cd "$(dirname "$0")/.." && pwd)
out=$root/publish/linux-x64
dist=$root/dist
rm -rf "$out"
mkdir -p "$dist"

# Invariant globalization: no dependency on the system's ICU version.
dotnet publish "$root/src/Gitdrasil.App" -c Release -r linux-x64 --self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none \
  -p:InvariantGlobalization=true -p:Version="$version" -p:FileVersion="$file_version" -o "$out"
rm -f "$out"/*.pdb
cp "$root/LICENSE" "$out/"
chmod 755 "$out/Gitdrasil"

# Portable tarball
tar -C "$root/publish" --transform "s,^linux-x64,gitdrasil-$version," -czf "$dist/Gitdrasil-$version-linux-x64.tar.gz" linux-x64

# Debian package. "~" makes 0.1.7~rc.1 sort before 0.1.7, as Debian expects of pre-releases.
# Any later "-" (from a branch name) becomes ".": Debian would read it as a revision separator.
deb_version=${version/-/\~}
deb_version=${deb_version//-/.}
pkg=$(mktemp -d)
trap 'rm -rf "$pkg"' EXIT
install -d "$pkg/DEBIAN" "$pkg/opt/gitdrasil" "$pkg/usr/bin" "$pkg/usr/share/applications" \
  "$pkg/usr/share/icons/hicolor/512x512/apps" "$pkg/usr/share/doc/gitdrasil"
cp -a "$out/." "$pkg/opt/gitdrasil/"
ln -s /opt/gitdrasil/Gitdrasil "$pkg/usr/bin/gitdrasil"
install -m 644 "$root/src/Gitdrasil.App/Assets/gitdrasil.png" "$pkg/usr/share/icons/hicolor/512x512/apps/gitdrasil.png"
install -m 644 "$root/LICENSE" "$pkg/usr/share/doc/gitdrasil/copyright"
cat > "$pkg/usr/share/applications/gitdrasil.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Gitdrasil
Comment=See and update many git repositories at once
Exec=/opt/gitdrasil/Gitdrasil
Icon=gitdrasil
Terminal=false
Categories=Development;RevisionControl;
StartupWMClass=Gitdrasil
EOF
cat > "$pkg/DEBIAN/control" <<EOF
Package: gitdrasil
Version: $deb_version
Architecture: amd64
Maintainer: Gitdrasil <https://github.com/jjdelgado/Gitdrasil>
Homepage: https://github.com/jjdelgado/Gitdrasil
Section: devel
Priority: optional
Depends: git, libc6, libgcc-s1, libstdc++6, libx11-6, libice6, libsm6, libfontconfig1
Installed-Size: $(du -sk "$pkg/opt" | cut -f1)
Description: See and update many git repositories at once
 Lists the git repositories in a folder with their branch, changes and pull
 requests, and fetches, pulls or switches branches in many of them at once.
EOF
find "$pkg" -type d -exec chmod 755 {} +
dpkg-deb --root-owner-group --build "$pkg" "$dist/gitdrasil_${deb_version}_amd64.deb"
ls -l "$dist"
