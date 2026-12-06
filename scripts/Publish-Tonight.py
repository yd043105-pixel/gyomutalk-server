"""Publishes, at 22:00 in Korea, the release drafts that the release workflow finished during the day, then checks what
schools and visitors will see. Server PCs install a new version that night and teacher PCs the next morning, so the
teacher program is never newer than the school server it talks to.

usage: Publish-Tonight.py <server|windows|mac> [--check-only]
  --check-only  publish nothing; only check the newest public release (used to try the checks).
A failed check fails the workflow, and GitHub mails the repository owner.
"""
import json
import os
import re
import subprocess
import sys
import time
import urllib.request
import xml.etree.ElementTree as ET

PRODUCT = sys.argv[1]
CHECK_ONLY = '--check-only' in sys.argv
REPO = os.environ.get('GITHUB_REPOSITORY', 'yd043105-pixel/gyomutalk-' + PRODUCT)
PAGE = 'https://gyomutalk-downloads.vercel.app/'
SPARKLE = '{http://www.andymatuschak.org/xml-namespaces/sparkle}'
NAME = {'server': '서버관리자용', 'windows': 'Windows 사용자용', 'mac': 'Mac 시험판'}[PRODUCT]


def gh(*args):
    # GitHub sometimes refuses one connection; a second try a little later usually goes through.
    for attempt in range(3):
        result = subprocess.run(['gh', *args], capture_output=True, text=True, encoding='utf-8')
        if result.returncode == 0:
            return result.stdout
        time.sleep(10 * (attempt + 1))
    raise RuntimeError('gh ' + ' '.join(args) + ': ' + result.stderr.strip())


def number(tag):
    return tuple(int(part) for part in tag[1:].split('.'))


def expected_assets(version):
    if PRODUCT == 'mac':
        zips = [f'gyomutalk-mac-{version}-macos-{arch}.zip' for arch in ('arm64', 'x64')]
        return zips + [z + '.sha256' for z in zips] + ['mac-results.json']
    setup = f'gyomutalk-{PRODUCT}-{version}-setup-win-x64.exe'
    return [setup, setup + '.sha256', 'appcast.xml']


def finished(release):
    """A draft the release workflow got all the way through: every file is there (the feed or results go last)."""
    if not release['draft'] or not re.fullmatch(r'v\d+\.\d+\.\d+', release['tag_name']):
        return False
    if release['prerelease'] != (PRODUCT == 'mac'):
        return False
    names = {a['name'] for a in release['assets'] if a['state'] == 'uploaded' and a['size'] > 0}
    return set(expected_assets(release['tag_name'][1:])) <= names


def fetch(url, headers=None):
    request = urllib.request.Request(url, headers={'User-Agent': 'gyomutalk-release-check', **(headers or {})})
    with urllib.request.urlopen(request, timeout=60) as response:
        return response.status, dict(response.headers), response.read()


def check(tag, releases):
    """Returns the problems, in words the teacher can act on."""
    version, problems = tag[1:], []
    release = next((r for r in releases if r['tag_name'] == tag), None)
    if release is None or release['draft']:
        return [f'{NAME} 새 버전({version})이 공개되지 않았습니다.']
    assets = {a['name']: a for a in release['assets']}
    missing = [n for n in expected_assets(version) if n not in assets]
    if missing:
        problems.append(f'{NAME} {version} 릴리즈에 파일이 빠졌습니다: ' + ', '.join(missing))
    if PRODUCT == 'mac':
        if not release['prerelease']:
            problems.append('Mac 시험판이 시험판(pre-release)으로 공개되지 않았습니다.')
    else:
        latest = json.loads(gh('api', f'repos/{REPO}/releases/latest'))['tag_name']
        if latest != tag:
            problems.append(f'{NAME}의 최신 릴리즈가 아직 {latest[1:]}입니다(새 버전 {version} 아님). 학교 프로그램이 새 버전을 찾지 못합니다.')
        # What installed programs read: the feed of the latest release, and the installer it names.
        try:
            _, _, body = fetch(f'https://github.com/{REPO}/releases/latest/download/appcast.xml')
            enclosure = ET.fromstring(body).find('.//item/enclosure')
            found = enclosure.get(SPARKLE + 'shortVersionString')
            url, length = enclosure.get('url'), int(enclosure.get('length'))
            if found != version:
                problems.append(f'학교 프로그램이 읽는 업데이트 목록이 아직 {found} 버전을 가리킵니다(새 버전 {version} 아님).')
            if not enclosure.get(SPARKLE + 'edSignature'):
                problems.append('업데이트 목록에 설치파일 서명이 없습니다. 학교 프로그램이 설치하지 않습니다.')
            status, head, _ = fetch(url, {'Range': 'bytes=0-0'})
            total = int(head.get('Content-Range', '/0').rsplit('/', 1)[1])
            if status not in (200, 206) or total != length:
                problems.append(f'업데이트 목록의 설치파일을 받을 수 없거나 크기가 다릅니다({status}, {total} ≠ {length}).')
        except Exception as error:  # noqa: BLE001 - any failure here means schools cannot update
            problems.append(f'업데이트 목록을 읽지 못했습니다: {error}')
    # The download page's buttons follow GitHub by themselves; its 'what changed' text must already know this version.
    try:
        _, _, page = fetch(PAGE)
        if f'data-version="{version}"'.encode() not in page:
            problems.append(f'다운로드 페이지의 ‘최근 달라진 점’에 새 버전({version}) 내용이 없습니다.')
    except Exception as error:  # noqa: BLE001
        problems.append(f'다운로드 페이지를 열지 못했습니다: {error}')
    return problems


def main():
    releases = json.loads(gh('api', f'repos/{REPO}/releases?per_page=30'))
    if CHECK_ONLY:
        public = [r for r in releases if not r['draft'] and r['prerelease'] == (PRODUCT == 'mac') and re.fullmatch(r'v\d+\.\d+\.\d+', r['tag_name'])]
        tag = max((r['tag_name'] for r in public), key=number)
    else:
        drafts = sorted((r for r in releases if finished(r)), key=lambda r: number(r['tag_name']))
        if not drafts:
            print('오늘 밤 공개할 릴리즈 초안이 없습니다.')
            return 0
        for draft in drafts:
            tag = draft['tag_name']
            if PRODUCT == 'mac':
                gh('release', 'edit', tag, '--repo', REPO, '--draft=false', '--prerelease', '--latest=false')
            else:
                gh('release', 'edit', tag, '--repo', REPO, '--draft=false', '--latest')
            print(f'{NAME} {tag[1:]} 공개')
        releases = json.loads(gh('api', f'repos/{REPO}/releases?per_page=30'))
    problems = check(tag, releases)
    for problem in problems:
        print(f'::error::{problem}')
    if problems:
        print("::error::Claude에게 '릴리즈 확인'이라고 말하면 원인을 찾아 고칩니다.")
        return 1
    print(f'{NAME} {tag[1:]} 확인 완료: 공개됨, 업데이트 목록과 설치파일, 다운로드 페이지가 맞습니다.')
    return 0


if __name__ == '__main__':
    sys.exit(main())
