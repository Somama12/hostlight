#!/usr/bin/env bash
# Builds the agent release artifacts into dist/:
#   hostlight-agent_<version>_linux_<arch>.tar.gz   binary, systemd unit, example config, LICENSE
#   hostlight-agent_<version>_<arch>.deb            Debian, Ubuntu (dpkg-deb)
#   hostlight-agent-<version>-1.<rpmarch>.rpm       RHEL, Fedora, Rocky, Alma (rpmbuild)
#   SHA256SUMS
# Usage: scripts/package-agent.sh VERSION [ARCH...]   (default arches: amd64 arm64)
# Needs go and dpkg-deb; rpmbuild for the .rpm (Ubuntu: apt-get install rpm). Without
# rpmbuild the .rpm is skipped with a warning (set REQUIRE_RPM=1 to fail instead, as CI does).
set -euo pipefail

version="${1:?usage: package-agent.sh VERSION [ARCH...]}"
version="${version#v}"
shift
arches=("$@")
[[ ${#arches[@]} -gt 0 ]] || arches=(amd64 arm64)
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
pkg="${root}/deploy/packaging/agent"
dist="${root}/dist"
work="$(mktemp -d)"
trap 'rm -rf "${work}"' EXIT
mkdir -p "${dist}"
# Reproducible archives: every file gets the commit time.
epoch="$(git -C "${root}" log -1 --format=%ct 2>/dev/null || date +%s)"
export SOURCE_DATE_EPOCH="${epoch}"

for arch in "${arches[@]}"; do
    case "${arch}" in
        amd64) rpmarch=x86_64 ;;
        arm64) rpmarch=aarch64 ;;
        *) echo "unsupported arch ${arch}" >&2; exit 2 ;;
    esac
    echo "==> ${arch}"
    bin="${work}/${arch}/hostlight-agent"
    (cd "${root}/src/agent" && CGO_ENABLED=0 GOOS=linux GOARCH="${arch}" \
        go build -trimpath -buildvcs=false -ldflags "-s -w -X main.version=${version}" -o "${bin}" ./cmd/hostlight-agent)

    # Tarball
    t="${work}/tar/hostlight-agent_${version}_linux_${arch}"
    mkdir -p "${t}"
    cp "${bin}" "${pkg}/hostlight-agent.service" "${root}/LICENSE" "${t}/"
    cp "${pkg}/agent.example.yaml" "${t}/agent.yaml"
    tar --sort=name --mtime="@${epoch}" --owner=0 --group=0 --numeric-owner -C "${work}/tar" \
        -czf "${dist}/hostlight-agent_${version}_linux_${arch}.tar.gz" "$(basename "${t}")"

    # Debian package
    d="${work}/deb-${arch}"
    install -D -m 0755 "${bin}" "${d}/usr/bin/hostlight-agent"
    install -D -m 0644 "${pkg}/hostlight-agent.service" "${d}/usr/lib/systemd/system/hostlight-agent.service"
    install -D -m 0640 "${pkg}/agent.example.yaml" "${d}/etc/hostlight/agent.yaml"
    install -D -m 0644 "${root}/LICENSE" "${d}/usr/share/doc/hostlight-agent/copyright"
    mkdir -p "${d}/DEBIAN"
    # Continuation lines of a Debian description start with one space.
    desc="$(printf ' %s\n' \
      "Collects CPU, memory, disk, network and log data on a Linux host and sends it" \
      "to a Hostlight server. Runs as the unprivileged hostlight user under systemd.")"
    cat >"${d}/DEBIAN/control" <<CONTROL
Package: hostlight-agent
Version: ${version}
Section: admin
Priority: optional
Architecture: ${arch}
Maintainer: Hostlight maintainers <https://github.com/Somama12/hostlight>
Homepage: https://github.com/Somama12/hostlight
Depends: adduser | passwd
Installed-Size: $(du -sk "${d}" | cut -f1)
Description: Hostlight agent: Linux host metrics and logs over OTLP
${desc}
CONTROL
    echo "/etc/hostlight/agent.yaml" >"${d}/DEBIAN/conffiles"
    install -m 0755 "${pkg}/scripts/postinstall.sh" "${d}/DEBIAN/postinst"
    install -m 0755 "${pkg}/scripts/preremove.sh" "${d}/DEBIAN/prerm"
    find "${d}" -exec touch -h -d "@${epoch}" {} +
    dpkg-deb --root-owner-group -Zgzip --build "${d}" "${dist}/hostlight-agent_${version}_${arch}.deb" >/dev/null

    # RPM package
    if ! command -v rpmbuild >/dev/null 2>&1; then
        [[ "${REQUIRE_RPM:-0}" == 1 ]] && { echo "rpmbuild not found (apt-get install rpm)" >&2; exit 1; }
        echo "warning: rpmbuild not found, skipping the .rpm for ${arch} (apt-get install rpm to build it)" >&2
        continue
    fi
    r="${work}/rpm-${arch}"
    mkdir -p "${r}/SOURCES"
    cp "${bin}" "${pkg}/hostlight-agent.service" "${pkg}/agent.example.yaml" "${root}/LICENSE" "${r}/SOURCES/"
    cat >"${r}/hostlight-agent.spec" <<SPEC
Name:           hostlight-agent
Version:        ${version//-/_}
Release:        1
Summary:        Hostlight agent: Linux host metrics and logs over OTLP
License:        Apache-2.0
URL:            https://github.com/Somama12/hostlight
Requires(pre):  shadow-utils
%global debug_package %{nil}
%global __strip /bin/true

%description
Collects CPU, memory, disk, network and log data on a Linux host and sends it
to a Hostlight server. Runs as the unprivileged hostlight user under systemd.

%install
install -D -m 0755 %{_sourcedir}/hostlight-agent %{buildroot}/usr/bin/hostlight-agent
install -D -m 0644 %{_sourcedir}/hostlight-agent.service %{buildroot}/usr/lib/systemd/system/hostlight-agent.service
install -D -m 0640 %{_sourcedir}/agent.example.yaml %{buildroot}/etc/hostlight/agent.yaml
install -D -m 0644 %{_sourcedir}/LICENSE %{buildroot}/usr/share/licenses/hostlight-agent/LICENSE

%files
/usr/bin/hostlight-agent
/usr/lib/systemd/system/hostlight-agent.service
%dir /etc/hostlight
%config(noreplace) /etc/hostlight/agent.yaml
%license /usr/share/licenses/hostlight-agent/LICENSE

%post
$(cat "${pkg}/scripts/postinstall.sh" | grep -v '^#!')

%preun
$(cat "${pkg}/scripts/preremove.sh" | grep -v '^#!')
SPEC
    rpmbuild --quiet -bb --target "${rpmarch}" --define "_topdir ${r}" --define "_sourcedir ${r}/SOURCES" \
        --define "_build_id_links none" --define "use_source_date_epoch_as_buildtime 1" \
        "${r}/hostlight-agent.spec" >/dev/null 2>&1 || rpmbuild -bb --target "${rpmarch}" --define "_topdir ${r}" \
        --define "_sourcedir ${r}/SOURCES" --define "_build_id_links none" "${r}/hostlight-agent.spec"
    cp "${r}"/RPMS/*/*.rpm "${dist}/"
done

(cd "${dist}" && sha256sum hostlight-agent* >SHA256SUMS)
echo "==> dist/"
ls -l "${dist}"
