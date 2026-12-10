"""Validate and review an offline candidate; --write replaces only the bundled snapshot. No credentials/network."""
import argparse
import difflib
import json
from datetime import date
from pathlib import Path
from urllib.parse import urlsplit

TARGET = Path(__file__).resolve().parents[1] / "src/Sdk/Providers/model-capacities.json"

def validate(items):
    assert isinstance(items, list), "Expected an entry array"
    keys = set()
    required = {"supplier", "model", "protocol", "contextWindow", "maxInputTokens", "maxOutputTokens", "source", "checkedOn"}
    for entry in items:
        assert set(entry) == required, "Unexpected or missing catalog fields"
        key = tuple(entry[field] for field in ("supplier", "model", "protocol"))
        assert all(isinstance(part, str) and part.strip() == part and part for part in key) and key[0] != "compatible" and key not in keys, "Invalid/duplicate native identity"
        keys.add(key)
        window, output, limit = entry["contextWindow"], entry["maxOutputTokens"], entry["maxInputTokens"]
        assert type(window) is int and window >= 1024 and type(output) is int and 0 < output < window
        assert limit is None or type(limit) is int and 0 < limit <= window
        source = urlsplit(entry["source"])
        assert source.scheme == "https" and source.netloc and not source.username and not source.query, "Source must be a credential-free documentation URL"
        date.fromisoformat(entry["checkedOn"])

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--candidate", type=Path, default=TARGET)
    parser.add_argument("--write", action="store_true")
    args = parser.parse_args()
    entries = json.loads(args.candidate.read_text(encoding="utf-8-sig")); validate(entries)
    text = json.dumps(sorted(entries, key=lambda item: (item["supplier"], item["model"], item["protocol"])), ensure_ascii=False, indent=2) + "\n"
    print("".join(difflib.unified_diff(TARGET.read_text(encoding="utf-8-sig").splitlines(True), text.splitlines(True), fromfile="bundled", tofile="candidate")), end="")
    if args.write: TARGET.write_text(text, encoding="utf-8")
    print(f"Validated {len(entries)} exact capacity entries; {'snapshot written' if args.write else 'review only'}.")

if __name__ == "__main__": main()
