#!/bin/sh
# Builds Basalt.app for macOS.
#
# A .app is a folder with a fixed shape, and macOS reads Info.plist inside it
# to find the name and the icon. Published first, then arranged: dotnet has no
# idea what a bundle is.
set -e

# NuGet needs the same physical path for the entry project and its project references.
root=$(cd "$(dirname "$0")/.." && pwd -P)
out=${1:-"$root/artifacts"}
runtime=${2:-osx-arm64}
framework=${3:-net10.0}
winforms_version=${4:-}
net11_assets=${BASALT_BUNDLE_NET11_ASSETS:-false}

case "$framework" in
  net10.0|net11.0) ;;
  *) echo "Specify net10.0 or net11.0 for the desktop runtime." >&2; exit 1 ;;
esac

case "$net11_assets" in
  true|false) ;;
  *) echo "BASALT_BUNDLE_NET11_ASSETS must be true or false." >&2; exit 1 ;;
esac

if [ "$framework" = net10.0 ] && [ -n "$winforms_version" ]; then
  echo "The WinForms version argument requires the net11.0 bundle." >&2
  exit 1
fi

mkdir -p "$out"
out=$(cd "$out" && pwd -P)

echo "Publishing for $runtime…"

set --
if [ -n "$winforms_version" ]; then
  set -- "-p:WinFormsVersion=$winforms_version"
fi

if [ "$framework" = net11.0 ]; then
  app="$out/Basalt-net11.app"
  package_root="$out/packages-net11"
  publish="$package_root/designer/$runtime.net11.0"
  net11_assets=true
else
  app="$out/Basalt.app"
  package_root="$out/packages"
  publish="$out/publish"
fi

dotnet msbuild "$root/build/Packages.proj" '-t:Designer;Checksums' \
  "-p:PackageRoot=$package_root" "-p:DesignerDirectory=$publish" "-p:RuntimeIdentifier=$runtime" \
  "-p:BasaltShellTargetFramework=$framework" "-p:BasaltPackNet11=$net11_assets" -nologo "$@"

echo "Assembling $app…"

staging=$(mktemp -d "$out/.basalt-app.XXXXXXXX")
staged_app="$staging/${app##*/}"
previous_app="$staging/previous.app"
installed=false

clean_staging() {
  if [ "$installed" = false ] && { [ -e "$previous_app" ] || [ -L "$previous_app" ]; }; then
    if [ -e "$app" ] || [ -L "$app" ] || ! mv "$previous_app" "$app"; then
      printf 'Previous bundle preserved at %s\n' "$previous_app" >&2
      return
    fi
  fi
  rm -rf "$staging"
}
trap clean_staging EXIT
trap 'exit 1' HUP INT TERM

mkdir -p "$staged_app/Contents/MacOS" "$staged_app/Contents/Resources"

cp "$root/src/Basalt.Shell/Info.plist" "$staged_app/Contents/Info.plist"
if [ "$framework" = net11.0 ]; then
  plist="$staged_app/Contents/Info.plist"
  bundle_id=$(plutil -extract CFBundleIdentifier raw "$plist")
  plutil -replace CFBundleIdentifier -string "$bundle_id.net11" "$plist"
  plutil -replace CFBundleDisplayName -string "Basalt (.NET 11)" "$plist"
  plutil -replace LSMinimumSystemVersion -string "15.0" "$plist"
fi
cp "$root/src/Basalt.Shell/Assets/basalt.icns" "$staged_app/Contents/Resources/basalt.icns"
cp -R "$publish/." "$staged_app/Contents/MacOS/"

chmod +x "$staged_app/Contents/MacOS/Basalt.Shell"

# Signed last: anything written into the bundle afterwards breaks the
# signature, which is why this is the final step.
echo "Signing…"
codesign --force --deep --sign - "$staged_app"

codesign --verify --deep --strict "$staged_app"
echo "The signature checks out."

# Rename the verified bundle on the same volume and retain the previous one until this succeeds.
if [ -e "$app" ] || [ -L "$app" ]; then
  mv "$app" "$previous_app"
fi
mv "$staged_app" "$app"
installed=true

echo "Done: $app"
