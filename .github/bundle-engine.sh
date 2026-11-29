#!/usr/bin/env bash
set -euo pipefail

target="$(realpath "$1")"
revision=f5523ae07d729b579be30976df8783a0b98c4559
root="https://raw.githubusercontent.com/akashdh11/skystream/$revision"
prefix=packages/cs3_engine/assets/engine
engine="$target/engine"
mkdir -p "$engine"
export root engine

gh api "repos/akashdh11/skystream/git/trees/$revision?recursive=1" \
  | jq -er --arg prefix "$prefix/" '.tree[] | select(.type == "blob" and (.path | startswith($prefix) and endswith(".jar"))) | [.path, .sha] | @tsv' \
  | xargs -n2 -P12 bash -c '
      set -euo pipefail
      name="${1##*/}"
      curl -fsSL --retry 3 "$root/$1" -o "$engine/$name"
      [[ "$(git hash-object "$engine/$name")" == "$2" ]]
    ' jellycloud-engine
test -f "$engine/engine-jvm.jar"
python3 .github/patch-engine.py "$engine"
cp .github/patch-engine.py "$target/"

curl -fsSL --retry 3 "$root/packages/cs3_engine/LICENSE" -o "$target/SkyStream-LICENSE"
cat > "$target/SOURCE.txt" <<EOF
SkyStream CS3 engine and its bundled dependencies, pinned to $revision.
Source and build instructions:
https://github.com/akashdh11/skystream/tree/$revision/packages/cs3_engine
https://github.com/akashdh11/skystream/blob/$revision/packages/cs3_engine/BUILD_INSTRUCTIONS.md
Eclipse Temurin 17.0.21.1+2 runtime files retain their original licenses in the archives.
Corresponding source and binaries: https://github.com/adoptium/temurin17-binaries/releases/tag/jdk-17.0.21.1%2B2
EOF

temurin="https://github.com/adoptium/temurin17-binaries/releases/download/jdk-17.0.21.1%2B2"
download_java() {
  curl -fsSL --retry 3 "$temurin/OpenJDK17U-jre_${2}_linux_hotspot_17.0.21.1_2.tar.gz" -o "$target/jre-$1.tar.gz"
  printf '%s  %s\n' "$3" "$target/jre-$1.tar.gz" | sha256sum --check
}
download_java x64 x64 5a092a0bc21de4c3d855480edd7945be9cfe157b38cdb84dac280511893bb009 &
first=$!
download_java arm64 aarch64 ed968eb2cde06ba38c3d957956cab7faced9181aaeebed4904f89e2e6efa8d11 &
second=$!
wait "$first"
wait "$second"
