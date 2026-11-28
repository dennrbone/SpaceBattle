from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest


SCRIPT = Path(__file__).with_name("check_coverage.py").resolve()


class CoverageCheckTest(unittest.TestCase):
    def setUp(self):
        workspace = TemporaryDirectory()
        self.addCleanup(workspace.cleanup)
        self.root = Path(workspace.name)
        (self.root / "src").mkdir()
        (self.root / "src/Application.cs").touch()
        self.results = self.root / "TestResults"
        self.results.mkdir()
        self.write_trx(1)

    def write_trx(self, executed):
        (self.results / "run.trx").write_text(
            '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
            f'<ResultSummary><Counters executed="{executed}" /></ResultSummary></TestRun>',
            encoding="utf-8",
        )

    def write_coverage(self, lines, valid_lines, branches, valid_branches, filename="src/Application.cs"):
        collector = self.results / "collector-run"
        collector.mkdir(exist_ok=True)
        (collector / "coverage.cobertura.xml").write_text(
            '<coverage line-rate="1" branch-rate="1" '
            f'lines-covered="{lines}" lines-valid="{valid_lines}" '
            f'branches-covered="{branches}" branches-valid="{valid_branches}">'
            '<sources><source>.</source></sources><packages><package><classes>'
            f'<class filename="{filename}" /></classes></package></packages></coverage>',
            encoding="utf-8",
        )

    def assert_check(self, exit_code, message):
        result = subprocess.run(
            [sys.executable, str(SCRIPT), str(self.results)],
            cwd=self.root,
            capture_output=True,
            text=True,
        )
        output = result.stdout + result.stderr
        self.assertEqual(result.returncode, exit_code, output)
        self.assertIn(message, output)

    def test_absolute_counts(self):
        cases = (
            ((10000, 10000, 10000, 10000), 0, "Application branches covered: 10000/10000"),
            ((9999, 10000, 10000, 10000), 1, "Application lines covered: 9999/10000"),
            ((10000, 10000, 9999, 10000), 1, "Application branches covered: 9999/10000"),
            ((10000, 10000, 0, 0), 0, "Application branches covered: 0/0"),
            ((0, 0, 0, 0), 1, "no measurable application lines"),
        )
        for counts, exit_code, message in cases:
            with self.subTest(counts=counts):
                self.write_coverage(*counts)
                self.assert_check(exit_code, message)

    def test_missing_report(self):
        self.assert_check(1, "Expected one Cobertura report, found 0")

    def test_trx_attachment_copy_is_ignored(self):
        self.write_coverage(100, 100, 2, 2)
        attachment = self.results / "run/In/runner"
        attachment.mkdir(parents=True)
        report = self.results / "collector-run/coverage.cobertura.xml"
        (attachment / report.name).write_bytes(report.read_bytes())
        self.assert_check(0, "Application lines covered: 100/100")

    def test_zero_executed_tests(self):
        self.write_trx(0)
        self.write_coverage(100, 100, 2, 2)
        self.assert_check(1, "No tests executed")

    def test_test_only_report(self):
        self.write_coverage(100, 100, 2, 2, filename="tests/ExampleTests.cs")
        self.assert_check(1, "only application sources under src/")

    def test_empty_scaffold(self):
        (self.root / "src/Application.cs").unlink()
        (self.root / "src/obj").mkdir()
        (self.root / "src/obj/Generated.cs").touch()
        self.write_trx(0)
        self.assert_check(0, "Coverage is not measured yet")
