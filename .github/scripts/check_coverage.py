import argparse
from pathlib import Path
from xml.etree import ElementTree


def check_coverage(results):
    source_root = Path("src").resolve()
    has_sources = any(
        path.is_file() and not {"bin", "obj"}.intersection(path.relative_to(source_root).parts)
        for path in source_root.rglob("*.cs")
    )
    if not has_sources:
        print("No application sources under src/. Coverage is not measured yet.")
        return

    executed_tests = sum(
        int(counters.attrib["executed"])
        for report in results.glob("*.trx")
        for counters in ElementTree.parse(report).findall("./{*}ResultSummary/{*}Counters")
    )
    if executed_tests <= 0:
        raise ValueError("No tests executed according to TRX reports.")
    print(f"Executed tests: {executed_tests}")

    # The TRX logger copies attachments into a separate, deeper directory.
    # shortcut: one test target, merge collector reports when adding more targets.
    reports = list(results.glob("*/coverage.cobertura.xml"))
    if len(reports) != 1:
        raise ValueError(f"Expected one Cobertura report, found {len(reports)}.")
    coverage = ElementTree.parse(reports[0]).getroot()
    if coverage.tag != "coverage":
        raise ValueError("Invalid Cobertura report root element.")

    lines_covered = int(coverage.attrib["lines-covered"])
    lines_valid = int(coverage.attrib["lines-valid"])
    branches_covered = int(coverage.attrib["branches-covered"])
    branches_valid = int(coverage.attrib["branches-valid"])
    if lines_valid <= 0:
        raise ValueError("Cobertura contains no measurable application lines.")

    # Coverlet reports filenames relative to the listed source roots.
    bases = [Path(source.text) for source in coverage.findall("./sources/source") if source.text]
    classes = coverage.findall("./packages/package/classes/class")
    if not classes or any(
        not any((base / item.attrib["filename"]).resolve().is_relative_to(source_root) for base in bases)
        for item in classes
    ):
        raise ValueError("Cobertura must contain only application sources under src/.")

    print(f"Application lines covered: {lines_covered}/{lines_valid}")
    print(f"Application branches covered: {branches_covered}/{branches_valid}")
    if not (0 <= lines_covered <= lines_valid and 0 <= branches_covered <= branches_valid):
        raise ValueError("Cobertura contains invalid coverage counts.")
    if lines_covered != lines_valid or branches_covered != branches_valid:
        raise ValueError("Application coverage must be 100% for both lines and branches.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="Check application coverage from VSTest results.")
    parser.add_argument("results_directory", type=Path)
    args = parser.parse_args()
    try:
        check_coverage(args.results_directory)
    except (ElementTree.ParseError, KeyError, OSError, ValueError) as error:
        parser.exit(1, f"Coverage check failed: {error}\n")
