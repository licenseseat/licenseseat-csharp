#!/usr/bin/env bash
# Called before the release build and again after the publishing environment gate.
set -euo pipefail

fail() {
    echo "::error::$1" >&2
    exit 1
}

case "$GITHUB_EVENT_NAME" in
    release)
        version=${RELEASE_TAG#v}
        ;;
    workflow_dispatch)
        version=$REQUESTED_VERSION
        [[ "$PUBLISH_TO_NUGET" == true || "$PUBLISH_TO_NUGET" == false ]] ||
            fail "Explicit publication choice required"
        ;;
    *)
        fail "Unsupported release event"
        ;;
esac

[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z]+([.-][0-9A-Za-z]+)*)?$ ]] ||
    fail "Invalid semantic version"
head=$(git rev-parse --verify HEAD)
[[ "$head" == "$GITHUB_SHA" ]] || fail "Checkout does not match the workflow commit"

expected_tag="v${version}"
if [[ "$GITHUB_EVENT_NAME" == release ]]; then
    [[ "$RELEASE_TAG" == "$expected_tag" ]] || fail "GitHub releases require the combined tag"
elif [[ "$GITHUB_REF" == refs/tags/nuget/* ]]; then
    # OpenUPM can discover a dotted version even inside a prefixed tag.
    [[ "$version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]] ||
        fail "NuGet-only markers require a stable version"
    expected_tag="nuget/${version//./_}"
    main=$(git show-ref --verify --hash refs/remotes/origin/main) ||
        fail "Missing origin/main history"
    git merge-base --is-ancestor "$head" "$main" ||
        fail "NuGet-only source must be reachable from origin/main"
fi

# A branch can validate the build, never publish it.
if [[ "$GITHUB_EVENT_NAME" == workflow_dispatch && "$PUBLISH_TO_NUGET" == false &&
      "$GITHUB_REF_TYPE" == branch && "$GITHUB_REF" == refs/heads/* ]]; then
    echo "Branch validation only"
else
    [[ "$GITHUB_REF_TYPE" == tag && "$GITHUB_REF" == "refs/tags/$expected_tag" ]] ||
        fail "Expected immutable tag $expected_tag"
    object=$(git show-ref --verify --hash "refs/tags/$expected_tag") ||
        fail "Missing release tag"
    [[ "$(git rev-parse --verify "$object^{commit}")" == "$head" ]] ||
        fail "Release tag no longer matches the workflow commit"
fi

project_version=$(sed -n 's:.*<Version>\([^<]*\)</Version>.*:\1:p' src/LicenseSeat/LicenseSeat.csproj | head -1)
unity_version=$(python3 -c 'import json; print(json.load(open("src/LicenseSeat.Unity/package.json", encoding="utf-8"))["version"])')
[[ "$version" == "$project_version" && "$version" == "$unity_version" ]] ||
    fail "Release, SDK, and Unity package versions must match"
grep -Fq "## [$version]" src/LicenseSeat.Unity/CHANGELOG.md ||
    fail "Unity changelog has no entry for the release version"

printf 'version=%s\n' "$version" >> "$GITHUB_OUTPUT"
