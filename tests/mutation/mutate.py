"""Mutation check: one deliberate bug at a time, the tests run, the file put back whatever happens.

    python tests/mutation/mutate.py <list.py> [--shard I/N] [--only TEXT]... [--no-baseline]

A list (tests/mutation/lists/*.py, here and in Fonts.Lib) defines M, a list of
(name, file, tests, old, new): `file` is relative to the repository the list is in, `old` must be found in it
exactly once, and `tests` says which tests have to fail: 'codecs', 'fonts', or 'both' (Codecs first, then Fonts.Lib).
A list may also set FILTER, the `dotnet test` filter for its 'codecs' tests (default: the SVG tests), and FONTS_FILTER,
the one for its 'fonts' tests (default: the tests of scenes and their text).
The 'codecs' tests run in the repository THIS SCRIPT is in (Codecs, or a flight's plane of it), also when a Fonts.Lib
list runs it; file edits are made in the repository the list is in. The repositories are expected side by side (Codecs/
and Fonts.Lib/ in one folder), so that Fonts.Lib builds against the Codecs source and a bug in the reader reaches its
tests.

Every bug is a rebuild and a test run, a minute or more each: the whole of a list is for CI
(.github/workflows/mutation.yml, split into shards). On a working machine use --only for the few that matter, given
several times in ONE call: each call runs the unmutated tests first, so a call per bug pays for that every time.
The exit code is 0 only when the unmutated tests pass and every bug was applied, built and caught.
"""
import argparse
import os
import re
import signal
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))      # the folder that holds Codecs/ and Fonts.Lib/
DEFAULT_FILTER = 'FullyQualifiedName~Svg|FullyQualifiedName~VectorScene'
REPO_ROOT = os.path.dirname(os.path.dirname(HERE))     # the repository this script is in: where the 'codecs' tests run
TESTS = {
    # (repository, test project, filter). The 'codecs' tests run in the repository this script is in (a flight's
    # folder is not named Codecs, and Fonts.Lib's lists run Codecs/tests/mutation/mutate.py), with the list's FILTER,
    # or the SVG one; the 'fonts' tests with its FONTS_FILTER, or the one here.
    'codecs': (None, 'tests/SharpAstro.Codecs.Tests/SharpAstro.Codecs.Tests.csproj', DEFAULT_FILTER),
    'fonts': ('Fonts.Lib', 'tests/SharpAstro.Fonts.Tests',
              'FullyQualifiedName~SceneText|FullyQualifiedName~SceneEffects|FullyQualifiedName~SceneRasterizer'),
}
TIMEOUT = 1200   # seconds for one build, and for one test run; a bug that makes a test hang counts as caught
# A test that has not ended after this long is a hang: VSTest stops the test host and names the test, so a bug that
# sends the code round a loop for ever costs this, not TIMEOUT. No test of any list comes near it.
HANG = '3m'
restored = set()  # the kinds whose test project is restored: once a run, not once a bug
NEW_GROUP = {} if os.name == 'nt' else {'start_new_session': True}   # on POSIX the tree is the process group


def workdir(kind):
    repo = TESTS[kind][0]
    return REPO_ROOT if repo is None else os.path.join(ROOT, repo)


def kill_tree(p):
    """Kills a command and every process it started (the test host, MSBuild's workers)."""
    if os.name == 'nt':
        # evidence: p is the dotnet this script started with Popen below, so /T reaches only its own children
        subprocess.run(['taskkill', '/T', '/F', '/PID', str(p.pid)], capture_output=True)
    else:
        try:
            # evidence: p leads the session made for it (NEW_GROUP), so the group holds only what it started
            os.killpg(p.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass


def dotnet(kind, args):
    """(exit code, output) of one dotnet command in the kind's repository, or None when it ran past TIMEOUT.

    Past TIMEOUT the command's whole tree is killed, not dotnet alone: subprocess.run(timeout=) kills its child only
    and then waits for the output pipe to close, which the test host (a grandchild) holds open. A bug that sent the
    decoder round a loop for ever kept that host spinning a core, and this script waiting on it, for good (56 minutes
    on a 4-core machine before the run was stopped by hand); on Linux the host was left spinning behind the next bug.
    """
    p = subprocess.Popen(['dotnet'] + args, cwd=workdir(kind), stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                         text=True, **NEW_GROUP)
    try:
        out, err = p.communicate(timeout=TIMEOUT)
        return p.returncode, out + err
    except subprocess.TimeoutExpired:
        kill_tree(p)
        p.communicate()   # returns now: nothing is left holding the pipes
        return None
    except BaseException:
        # An interrupt (or any other exit) must not leave the build or the spinning test host behind, as
        # subprocess.run did not: kill the tree, then let it go on.
        kill_tree(p)
        raise


def first_error(out):
    errors = re.findall(r'error [A-Z]+\d+: [^\[]+', out)
    return errors[0][:200] if errors else out[-400:]


def run(kind, show=False):
    """(verdict, detail, skipped) of one build and test run. With `show`, failing tests' messages are printed.

    The build and the tests are two commands. As one `dotnet test`, MSBuild's worker processes (15 of them, about
    0.8 GB, measured on a 4-core machine) stayed alive through the whole test run, beside a test host that took 2 GB
    on the JPEG 2000 tests; built with -nodeReuse:false they exit with the build. The restore is done once a run,
    not once a bug: it was half of a build that had nothing to compile (19 s of 38).
    """
    project, test_filter = TESTS[kind][1:]
    if kind not in restored:
        done = dotnet(kind, ['restore', project, '-p:Configuration=Release'])
        if done is None or done[0] != 0:
            return 'BUILD ERROR', 'restore: ' + ('timed out' if done is None else first_error(done[1])), 0
        restored.add(kind)
    done = dotnet(kind, ['build', project, '-c', 'Release', '--no-restore', '-nodeReuse:false'])
    if done is None or done[0] != 0:
        return 'BUILD ERROR', 'timed out' if done is None else first_error(done[1]), 0
    test = ['test', project, '-c', 'Release', '--no-build', '--filter', test_filter,
            '--blame-hang-timeout', HANG, '--blame-hang-dump-type', 'none']
    done = dotnet(kind, test)
    if done is None:
        return 'CAUGHT (timeout)', '', 0
    out = done[1]
    if 'The specified inactivity time of' in out:
        # A test ran past HANG and VSTest stopped the host: the bug made it hang, which is caught.
        running = re.search(r'The tests? running when the crash occurred:\s*\n((?:[ \t]*\S[^\n]*\n?)+)', out)
        detail = ' '.join(running.group(1).split()) if running else ''
        detail = detail.split(' This test may, or may not')[0]   # VSTest's boilerplate after the test's name
        return 'CAUGHT (hang)', detail[:300], 0
    m = re.search(r'(Failed|Passed)!\s+- Failed:\s+(\d+), Passed:\s+(\d+), Skipped:\s+(\d+)', out)
    if m is None:
        # Built, but the test run printed no summary: the test host died, or the filter matched nothing.
        return 'NO TEST RESULT', out[-400:], 0
    if int(m.group(2)) > 0:
        if show:
            # What failed and why, as the test runner printed it (the lines from each [FAIL] to the next result).
            # Again, with the logger that prints each failing test's message (its summary line is another, so
            # the verdict comes from the first run). Built already: this is the tests alone.
            again = dotnet(kind, test + ['--logger', 'console;verbosity=normal'])
            if again is not None:
                text = again[1]
                print(text[max(0, text.find('  Failed ') - 200):][:20000], flush=True)
        failed = sorted(set(re.findall(r'\]\s+SharpAstro\.[\w.]+\.(\w+\.\w+)[^\n]*\[FAIL\]', out)))
        return 'CAUGHT by %s' % m.group(2), ', '.join(failed)[:300], int(m.group(4))
    return 'MISSED', '%s passed' % m.group(3), int(m.group(4))


def available(kind):
    return os.path.isdir(workdir(kind))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('list')
    parser.add_argument('--shard', default='0/1', help='I/N: every Nth bug, starting at the Ith')
    parser.add_argument('--only', action='append', default=[], help='only bugs whose name contains this')
    parser.add_argument('--no-baseline', action='store_true', help='do not run the unmutated tests first')
    args = parser.parse_args()

    listed = os.path.abspath(args.list)
    repo_root = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(listed))))   # <repo>/tests/mutation/lists/x.py
    scope = {}
    exec(compile(open(listed, encoding='utf-8').read(), listed, 'exec'), scope)
    TESTS['codecs'] = TESTS['codecs'][:2] + (scope.get('FILTER', DEFAULT_FILTER),)
    TESTS['fonts'] = TESTS['fonts'][:2] + (scope.get('FONTS_FILTER', TESTS['fonts'][2]),)
    index, count = (int(x) for x in args.shard.split('/'))
    bugs = [b for i, b in enumerate(scope['M']) if i % count == index]
    if args.only:
        bugs = [b for b in bugs if any(o in b[0] for o in args.only)]

    results = []      # (name, verdict, detail)
    ok = True

    # The unmutated tests first: a bug is only "caught" if the tests pass without it, and tests that are skipped
    # (no browser on this machine) catch nothing, so the number skipped is printed.
    if not args.no_baseline:
        kinds = sorted({k for b in bugs for k in (('codecs', 'fonts') if b[2] == 'both' else (b[2],))})
        for kind in kinds:
            if not available(kind):
                results.append(('(unmutated, %s)' % kind, 'NOT RUN', os.path.basename(workdir(kind)) + ' is not beside this repository'))
                continue
            verdict, detail, skipped = run(kind, show=True)
            good = verdict == 'MISSED'
            ok &= good
            results.append(('(unmutated, %s)' % kind, 'PASS' if good else 'BASELINE ' + verdict, '%s, %d skipped' % (detail, skipped)))
            print(results[-1], flush=True)

    for name, relative, tests, old, new in bugs if ok else []:
        path = os.path.join(repo_root, relative)
        raw = open(path, 'rb').read()
        bom = raw.startswith(b'\xef\xbb\xbf')
        crlf = raw.count(b'\r\n') > raw.count(b'\n') // 2
        text = raw[3 if bom else 0:].decode('utf-8').replace('\r\n', '\n')
        if text.count(old) != 1:
            results.append((name, 'NOT APPLIED', '%d matches in %s' % (text.count(old), relative)))
            print(results[-1], flush=True)
            continue
        mutated = text.replace(old, new)
        if crlf:
            mutated = mutated.replace('\n', '\r\n')
        try:
            # evidence: a tracked source file, whose bytes are held in `raw` and written back in the finally below
            open(path, 'wb').write((b'\xef\xbb\xbf' if bom else b'') + mutated.encode('utf-8'))
            verdict, detail = 'MISSED', ''
            for kind in (('codecs', 'fonts') if tests == 'both' else (tests,)):
                if not available(kind):
                    detail = (detail + '; ' if detail else '') + os.path.basename(workdir(kind)) + ' is not beside this repository, its tests did not run'
                    continue
                verdict, detail, _ = run(kind)
                if verdict != 'MISSED':
                    if verdict.startswith('CAUGHT') and tests == 'both':
                        verdict += ' (%s)' % kind
                    break
        finally:
            # evidence: writes back the bytes read from this same file before the bug was applied
            open(path, 'wb').write(raw)
        results.append((name, verdict, detail))
        print(results[-1], flush=True)

    caught = sum(r[1].startswith('CAUGHT') for r in results)
    missed = [r for r in results if r[1] == 'MISSED']
    other = [r for r in results if not r[1].startswith('CAUGHT') and r[1] not in ('MISSED', 'PASS')]
    summary = ['### Mutation check: %s, shard %s' % (os.path.basename(listed), args.shard), '',
               '%d caught, %d missed, %d not judged.' % (caught, len(missed), len(other)), '',
               '| Bug | Verdict | Detail |', '|---|---|---|']
    for name, verdict, detail in results:
        mark = '**%s**' % verdict if (name, verdict, detail) in missed or (name, verdict, detail) in other else verdict
        summary.append('| %s | %s | %s |' % (name.replace('|', '\\|'), mark, detail.replace('|', '\\|').replace('\n', ' ')))
    print('\n'.join(summary))
    target = os.environ.get('GITHUB_STEP_SUMMARY')
    if target:
        with open(target, 'a', encoding='utf-8') as f:
            f.write('\n'.join(summary) + '\n\n')
    return 0 if ok and not missed and not other else 1


if __name__ == '__main__':
    sys.exit(main())
