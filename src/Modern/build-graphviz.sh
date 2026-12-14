#!/usr/bin/env bash
# Build the native Graphviz layout tool for the current Linux or macOS SDK RID.
set -euo pipefail
version=16.1.2
archive="graphviz-$version.tar.xz"
url="https://gitlab.com/api/v4/projects/4207231/packages/generic/graphviz-releases/$version/$archive"
sha256=9780938f03659e2effbbfbbaec94940108e794199b73196fa339ca911890e8c9
rid=$(dotnet msbuild "$(dirname "$0")/Avalonia/Reko.Modern.Avalonia.csproj" -getProperty:NETCoreSdkPortableRuntimeIdentifier)
dest="$(cd "$(dirname "$0")" && pwd)/Avalonia/obj/graphviz/$rid"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
if [[ $# -eq 1 ]]; then
    cp "$1" "$work/$archive"
else
    curl -fLSs "$url" -o "$work/$archive"
fi
cd "$work"
echo "$sha256  $archive" | shasum -a 256 -c -
tar xf "$archive"
cd "graphviz-$version"
# Link the Graphviz engines and output plugins directly into dot.
./configure --enable-static --disable-shared --disable-ltdl --disable-swig \
    --without-x --without-libgd --without-pangocairo --without-gts --without-expat \
    --without-smyrna --without-qt --without-devil --without-ghostscript --without-ann
make -j"${JOBS:-6}" -C lib
make -j"${JOBS:-6}" -C plugin
make -C cmd/dot dot_static
mkdir -p "$dest/bin"
install -m 755 cmd/dot/dot_static "$dest/bin/dot"
cp COPYING AUTHORS "$dest/"
echo "$url" > "$dest/SOURCE.txt"
echo 'digraph {a -> b}' | "$dest/bin/dot" -Tjson0 >/dev/null
"$dest/bin/dot" -V
