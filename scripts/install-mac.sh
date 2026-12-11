#!/bin/sh
# Builds avamux.app for this Mac and installs it in ~/Applications (or $AVAMUX_APP_DIR), with the `avamux` command
# in ~/.local/bin. Run it again after changing the code to update. Needs the .NET SDK; sips, iconutil, plutil and
# codesign come with macOS.
#
# The app is signed ad hoc (for this Mac only), which is all a locally built app needs. Kinds of file added to
# Finder's Open With from Settings → Open with avamux live in the app's Info.plist; they are carried over to the new
# build unless --no-open-with is given (which is also how to take avamux back out of Open With on a Mac).
set -eu
keep_open_with=1
for arg in "$@"; do
  case "$arg" in
    --no-open-with) keep_open_with=0 ;;
    *) echo "Unknown option: $arg (the only one is --no-open-with)" >&2; exit 2 ;;
  esac
done
[ "$(uname -s)" = Darwin ] || { echo "This script is for macOS; on Linux, use scripts/install-linux.sh." >&2; exit 1; }

repo="$(cd "$(dirname "$0")/.." && pwd -P)"
case "$(uname -m)" in arm64) rid=osx-arm64 ;; *) rid=osx-x64 ;; esac
apps="${AVAMUX_APP_DIR:-$HOME/Applications}"
app="$apps/avamux.app"
new="$apps/avamux.app.new"
version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$repo/Directory.Build.props" | head -1)"
[ -n "$version" ] || version=0.1.0
lsregister=/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister

rm -rf "$new"
mkdir -p "$new/Contents/MacOS" "$new/Contents/Resources"
# Self-contained: an app started from Finder does not get the PATH (or DOTNET_ROOT) a terminal has, so it brings
# its own .NET runtime instead of looking for one.
dotnet publish "$repo/src/Avamux" -c Release -r "$rid" --self-contained true -o "$new/Contents/MacOS" --nologo -v quiet

# The icon, at every size macOS asks for.
work="$(mktemp -d)"
iconset="$work/avamux.iconset"
mkdir -p "$iconset"
for size in 16 32 128 256 512; do
  sips -z "$size" "$size" "$repo/src/Avamux/Assets/avamux.png" --out "$iconset/icon_${size}x${size}.png" >/dev/null
  sips -z "$((size * 2))" "$((size * 2))" "$repo/src/Avamux/Assets/avamux.png" --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$iconset" -o "$new/Contents/Resources/avamux.icns"
rm -rf "$work"

cat > "$new/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>CFBundleName</key>
	<string>avamux</string>
	<key>CFBundleDisplayName</key>
	<string>avamux</string>
	<key>CFBundleIdentifier</key>
	<string>local.avamux</string>
	<key>CFBundleExecutable</key>
	<string>avamux</string>
	<key>CFBundleIconFile</key>
	<string>avamux</string>
	<key>CFBundlePackageType</key>
	<string>APPL</string>
	<key>CFBundleShortVersionString</key>
	<string>$version</string>
	<key>CFBundleVersion</key>
	<string>$version</string>
	<key>LSMinimumSystemVersion</key>
	<string>12.0</string>
	<key>LSApplicationCategoryType</key>
	<string>public.app-category.developer-tools</string>
	<key>NSHighResolutionCapable</key>
	<true/>
</dict>
</plist>
PLIST

# The kinds of file the old build was added to Open With for.
if [ "$keep_open_with" = 1 ] && [ -f "$app/Contents/Info.plist" ]; then
  if types="$(plutil -extract CFBundleDocumentTypes json -o - "$app/Contents/Info.plist" 2>/dev/null)"; then
    plutil -insert CFBundleDocumentTypes -json "$types" "$new/Contents/Info.plist"
    echo "Kept the kinds of file avamux is in Open With for (--no-open-with leaves them out)."
  fi
fi

codesign --force --deep --sign - "$new"

# Swap the new build in; a running avamux keeps working until it is restarted.
rm -rf "$app.old"
[ -d "$app" ] && mv "$app" "$app.old"
mv "$new" "$app"
rm -rf "$app.old"
"$lsregister" -f "$app" >/dev/null 2>&1 || true

mkdir -p "$HOME/.local/bin"
ln -sf "$app/Contents/MacOS/avamux" "$HOME/.local/bin/avamux"
echo "Installed $app (command: ~/.local/bin/avamux; add ~/.local/bin to your PATH if it is not there)."
