#!/usr/bin/env bash
# Exercise the release entry point with disposable Git objects and synthetic refs.
set -euo pipefail

validator="$(cd "$(dirname "$0")" && pwd)/validate-release-source.sh"
fixture=$(mktemp -d)
trap 'rm -rf -- "$fixture"' EXIT
cd "$fixture"
unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_COMMON_DIR GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_SYSTEM=/dev/null
git init -q
git config user.name "Release test"
git config user.email "fixture@example.invalid"
git commit -qm "Initial source" --allow-empty
source_commit=$(git rev-parse HEAD)
git commit -qm "Main advanced" --allow-empty
main=$(git rev-parse HEAD)
git update-ref refs/remotes/origin/main "$main"
git checkout -q --detach "$source_commit"

mkdir -p src/LicenseSeat src/LicenseSeat.Unity
metadata() {
    printf '<Project><PropertyGroup><Version>%s</Version></PropertyGroup></Project>\n' "$1" > src/LicenseSeat/LicenseSeat.csproj
    printf '{"version":"%s"}\n' "$1" > src/LicenseSeat.Unity/package.json
    printf '## [%s] - 2026-01-01\n' "$1" > src/LicenseSeat.Unity/CHANGELOG.md
}

check() {
    local expected=$1 event=$2 ref=$3 version=$4 publish=$5 sha=${6:-$source_commit}
    local kind=tag release_tag='' result
    if [[ "$ref" == refs/heads/* ]]; then kind=branch; fi
    if [[ "$event" == release ]]; then release_tag=${ref#refs/tags/}; fi
    : > output
    if GITHUB_EVENT_NAME="$event" GITHUB_REF="$ref" GITHUB_REF_TYPE="$kind" GITHUB_SHA="$sha" \
        RELEASE_TAG="$release_tag" REQUESTED_VERSION="$version" PUBLISH_TO_NUGET="$publish" \
        GITHUB_OUTPUT="$fixture/output" bash "$validator" > log 2>&1; then
        result=$(cat output)
    else
        test ! -s output
        result=rejected
    fi
    if [[ "$result" != "$expected" ]]; then
        cat log >&2
        echo "Expected $expected, got $result for $event $ref $version publish=$publish SHA=$sha" >&2
        exit 1
    fi
    echo "PASS $event $ref $version publish=$publish SHA=$sha => $result"
}

metadata 0.7.0
marker=refs/tags/nuget/0_7_0
combined=refs/tags/v0.7.0
git update-ref "$combined" "$source_commit"
check version=0.7.0 release "$combined" '' ''
check version=0.7.0 workflow_dispatch "$combined" 0.7.0 true
check version=0.7.0 workflow_dispatch refs/heads/main 0.7.0 false
check rejected workflow_dispatch refs/heads/main 0.7.0 true
check rejected workflow_dispatch refs/heads/nuget/0_7_0 0.7.0 true
check rejected workflow_dispatch "$marker" 0.7.0 true # Tag absent.
git update-ref "$marker" "$source_commit"
check version=0.7.0 workflow_dispatch "$marker" 0.7.0 false
check version=0.7.0 workflow_dispatch "$marker" 0.7.0 true
git update-ref refs/remotes/origin/main "$source_commit"
check version=0.7.0 workflow_dispatch "$marker" 0.7.0 true
git update-ref refs/remotes/origin/main "$main"
check rejected release "$marker" '' ''
check rejected push "$marker" 0.7.0 true
check rejected workflow_dispatch "$marker" 0.7.1 true
check rejected workflow_dispatch "$marker" 0.7.0 true "$main"
git update-ref "$marker" "$main"
check rejected workflow_dispatch "$marker" 0.7.0 true
git update-ref "$marker" "$source_commit"
git update-ref -d refs/remotes/origin/main
check rejected workflow_dispatch "$marker" 0.7.0 true
unrelated=$(git commit-tree HEAD^{tree} -m "Unrelated history")
git update-ref refs/remotes/origin/main "$unrelated"
check rejected workflow_dispatch "$marker" 0.7.0 true
git update-ref refs/remotes/origin/main "$main"

for name in arbitrary nuget/v0.7.0 nuget/0.7.0 nuget/0_7_1 nuget/0_7_0-extra v0.7.1; do
    git update-ref "refs/tags/$name" "$source_commit"
    check rejected workflow_dispatch "refs/tags/$name" 0.7.0 true
done

echo '<Version>0.7.1</Version>' > src/LicenseSeat/LicenseSeat.csproj
check rejected workflow_dispatch "$marker" 0.7.0 true
metadata 0.7.0
echo '{"version":"0.7.1"}' > src/LicenseSeat.Unity/package.json
check rejected workflow_dispatch "$marker" 0.7.0 true
metadata 0.7.0
: > src/LicenseSeat.Unity/CHANGELOG.md
check rejected workflow_dispatch "$marker" 0.7.0 true

metadata 00.7.0
git update-ref refs/tags/nuget/00_7_0 "$source_commit"
check rejected workflow_dispatch refs/tags/nuget/00_7_0 00.7.0 true

metadata 0.7.0-rc.1
git update-ref refs/tags/v0.7.0-rc.1 "$source_commit"
git update-ref refs/tags/nuget/0_7_0-rc_1 "$source_commit"
check rejected workflow_dispatch refs/tags/nuget/0_7_0-rc_1 0.7.0-rc.1 true
check version=0.7.0-rc.1 workflow_dispatch refs/tags/v0.7.0-rc.1 0.7.0-rc.1 true
check version=0.7.0-rc.1 release refs/tags/v0.7.0-rc.1 '' ''
