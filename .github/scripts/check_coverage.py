import argparse
from pathlib import Path
import re
from xml.etree import ElementTree


GENERATOR_RELATIVE_PATH = Path("tools/SpaceBattle.AdapterGenerator")
CONDITION_COVERAGE_RE = re.compile(r"^\s*\d+(?:[.,]\d+)?%\s*\((\d+)/(\d+)\)\s*$")


def has_cs_sources(root):
    return root.is_dir() and any(
        path.is_file() and not {"bin", "obj"}.intersection(path.relative_to(root).parts)
        for path in root.rglob("*.cs")
    )


def resolve_source_path(bases, filename):
    candidates = [(base / filename).resolve() for base in bases]
    for candidate in candidates:
        if candidate.is_file():
            return candidate
    return candidates[0] if len(candidates) == 1 else None


def summarize_class_metrics(item):
    lines = item.findall("./lines/line")
    lines_valid = 0
    lines_covered = 0
    branches_valid = 0
    branches_covered = 0
    for line in lines:
        hits = int(line.attrib["hits"])
        if hits < 0:
            raise ValueError("Cobertura contains negative line hit counts.")
        lines_valid += 1
        if hits > 0:
            lines_covered += 1

        branch_flag = line.attrib.get("branch", "False").lower()
        if branch_flag == "true":
            condition_coverage = line.attrib.get("condition-coverage")
            if condition_coverage is None:
                raise ValueError("Cobertura branch line is missing condition-coverage.")
            match = CONDITION_COVERAGE_RE.fullmatch(condition_coverage)
            if match is None:
                raise ValueError(f"Cobertura branch line has invalid condition-coverage '{condition_coverage}'.")
            covered = int(match.group(1))
            valid = int(match.group(2))
            if valid <= 0 or not (0 <= covered <= valid):
                raise ValueError(f"Cobertura branch line has invalid branch counts '{condition_coverage}'.")
            branches_covered += covered
            branches_valid += valid
        elif branch_flag != "false":
            raise ValueError(f"Cobertura contains invalid branch attribute '{line.attrib['branch']}'.")

    return lines_covered, lines_valid, branches_covered, branches_valid


def check_coverage(results):
    source_root = Path("src").resolve()
    generator_root = GENERATOR_RELATIVE_PATH.resolve()
    required_roots = []
    if has_cs_sources(source_root):
        required_roots.append(("src/", source_root))
    if has_cs_sources(generator_root):
        required_roots.append(("tools/SpaceBattle.AdapterGenerator/", generator_root))

    if not required_roots:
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
    if not classes or not bases:
        raise ValueError(
            "Cobertura must contain only application sources under src/ and tools/SpaceBattle.AdapterGenerator/."
        )

    root_metrics = {label: [0, 0, 0, 0] for label, _ in required_roots}

    for item in classes:
        resolved = resolve_source_path(bases, item.attrib["filename"])
        matched = next(
            ((label, root) for label, root in required_roots if resolved is not None and resolved.is_relative_to(root)),
            None,
        )
        if matched is None:
            raise ValueError(
                "Cobertura must contain only application sources under src/ and tools/SpaceBattle.AdapterGenerator/."
            )
        label, _ = matched
        metrics = summarize_class_metrics(item)
        for idx, value in enumerate(metrics):
            root_metrics[label][idx] += value

    for label, _ in required_roots:
        lc, lv, bc, bv = root_metrics[label]
        print(f"{label} lines covered: {lc}/{lv}")
        print(f"{label} branches covered: {bc}/{bv}")

    print(f"Application lines covered: {lines_covered}/{lines_valid}")
    print(f"Application branches covered: {branches_covered}/{branches_valid}")

    for label, _ in required_roots:
        lc, lv, bc, bv = root_metrics[label]
        if lv <= 0:
            raise ValueError(f"Cobertura is missing measurable line data for {label}.")
        if lc != lv or bc != bv:
            raise ValueError(f"Coverage for {label} must be 100% for both lines and branches.")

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
