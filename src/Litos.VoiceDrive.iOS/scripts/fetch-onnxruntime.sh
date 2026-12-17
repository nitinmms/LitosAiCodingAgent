#!/bin/zsh
# Puts ONNX Runtime's iOS framework in Vendor/onnxruntime.xcframework (about 200 MB, not committed), and the
# macOS library in Vendor/macos for running the tests on the Mac (swift test).
# It comes from Microsoft's own NuGet package, the same one Litos.VoiceDrive.Core uses: taken from the local NuGet
# cache when it is there, otherwise downloaded from nuget.org. (Microsoft's Swift package repository is gone.)
set -euo pipefail
VERSION=${ORT_VERSION:-1.25.1}
HERE=${0:A:h}/..
OUT=$HERE/Vendor
[[ -d $OUT/onnxruntime.xcframework && -f $OUT/macos/libonnxruntime.dylib ]] && { echo "Already there: $OUT"; exit 0; }
PKG=$HOME/.nuget/packages/microsoft.ml.onnxruntime/$VERSION
WORK=$(mktemp -d)
trap 'rm -rf $WORK' EXIT
if [[ ! -f $PKG/runtimes/ios/native/onnxruntime.xcframework.zip ]]; then
  echo "Downloading Microsoft.ML.OnnxRuntime $VERSION from nuget.org…"
  curl -fsSL "https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime/$VERSION/microsoft.ml.onnxruntime.$VERSION.nupkg" -o $WORK/ort.nupkg
  unzip -q $WORK/ort.nupkg 'runtimes/ios/native/*' 'runtimes/osx-arm64/native/*' 'build/native/include/*' -d $WORK/pkg
  PKG=$WORK/pkg
fi
mkdir -p $OUT/macos/include
rm -rf $OUT/onnxruntime.xcframework
unzip -q $PKG/runtimes/ios/native/onnxruntime.xcframework.zip -d $OUT
cp $PKG/runtimes/osx-arm64/native/libonnxruntime.dylib $OUT/macos/libonnxruntime.$VERSION.dylib
ln -sf libonnxruntime.$VERSION.dylib $OUT/macos/libonnxruntime.dylib
cp $PKG/build/native/include/*.h $OUT/macos/include/
echo "ONNX Runtime $VERSION ready in $OUT/onnxruntime.xcframework"
