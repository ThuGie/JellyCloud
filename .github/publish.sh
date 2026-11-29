#!/usr/bin/env bash
set -euo pipefail

project=JellyCloud.csproj
base_version="$(dotnet msbuild "$project" -getProperty:Version)"
abi="$(dotnet msbuild "$project" -getItem:PackageReference | jq -er '.Items.PackageReference[] | select(.Identity == "Jellyfin.Controller") | .Version')"
[[ "$base_version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ && "$abi" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
(( GITHUB_RUN_NUMBER < 65535 ))
version="$base_version.$GITHUB_RUN_NUMBER"
tag="v$version"
asset="JellyCloud-$version.zip"
assembly="Jellyfin.Plugin.JellyCloud.dll"
temp="$(mktemp -d)"
trap 'rm -rf "$temp"' EXIT

dotnet build "$project" --configuration Release --output "$temp/build" \
  -p:Version="$version" -p:AssemblyVersion="$version" -p:FileVersion="$version" \
  -p:ContinuousIntegrationBuild=true

if gh release view "$tag" --repo "$GITHUB_REPOSITORY" >/dev/null 2>&1; then
  # A retry keeps the previously published ZIP and its checksum.
  gh release download "$tag" --repo "$GITHUB_REPOSITORY" --pattern "$asset" --dir "$temp"
else
  mkdir -p "$temp/package/cloudstream"
  cp "$temp/build/$assembly" "$temp/package/"
  bash .github/bundle-engine.sh "$temp/package/cloudstream"
  (cd "$temp/package" && zip -q -r "$temp/$asset" "$assembly" cloudstream)
  gh release create "$tag" "$temp/$asset" --repo "$GITHUB_REPOSITORY" \
    --target "$GITHUB_SHA" --title "JellyCloud $version" \
    --notes "Automated build of `$GITHUB_SHA` for Jellyfin $abi."
fi

checksum="$(md5sum "$temp/$asset" | cut -d ' ' -f 1)"
published="$(gh release view "$tag" --repo "$GITHUB_REPOSITORY" --json publishedAt --jq .publishedAt)"
source_url="https://github.com/$GITHUB_REPOSITORY/releases/download/$tag/$asset"
endpoint="repos/$GITHUB_REPOSITORY/contents/manifest.json"

gh api "$endpoint?ref=main" > "$temp/current.json"
file_sha="$(jq -er '.sha' "$temp/current.json")"
jq -er '.content' "$temp/current.json" | base64 -d > "$temp/manifest.json"
jq --arg version "$version" --arg abi "$abi.0" --arg checksum "$checksum" \
  --arg source "$source_url" --arg published "$published" --arg commit "$GITHUB_SHA" '
  .[0].versions |= (
    map(select(.version != $version)) + [{
      version: $version,
      changelog: ("Automated build from " + $commit[0:12] + "."),
      targetAbi: $abi,
      sourceUrl: $source,
      checksum: $checksum,
      timestamp: $published
    }] | sort_by(.version | split(".") | map(tonumber)) | reverse
  )
' "$temp/manifest.json" > "$temp/next.json"

if ! cmp -s "$temp/manifest.json" "$temp/next.json"; then
  jq -n --arg sha "$file_sha" --arg content "$(base64 -w0 "$temp/next.json")" \
    --arg message "Publish JellyCloud $version" \
    '{sha: $sha, content: $content, message: $message, branch: "main"}' > "$temp/update.json"
  gh api "$endpoint" --method PUT --input "$temp/update.json" --silent
fi
