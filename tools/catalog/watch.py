#!/usr/bin/env python3
"""What is new on the Hugging Face Hub that the catalog does not have yet.

The catalog is editorial: a model gets in after someone has loaded it on a real engine, tried it and signed the
catalog (tools/catalog/draft, then tools/catalog/sign.sh). Nothing here adds a model. This lists what is worth that
work: the GGUF repositories the catalog's own converters have published since its newest model, first the ones from
labs the catalog already carries, then the most downloaded of the rest.

    tools/catalog/watch.py [--since YYYY-MM-DD] [--min-downloads N] [--picks catalog/picks.json]

Prints Markdown. Exits 0 whether or not anything is new, and 0 with a note when the Hub cannot be reached, so a
scheduled run never fails on what it finds. Only public Hub endpoints are read, without a token.
"""
import argparse
import datetime
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request

HUB = os.environ.get("WICKED_HUB", "https://huggingface.co")
CHAT_TAGS = {"conversational", "text-generation", "image-text-to-text", "any-to-any"}


def get(path):
    request = urllib.request.Request(HUB + path, headers={"User-Agent": "wicked-catalog-watch"})
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.load(response)


def base_model(tags):
    """The model a GGUF repository was made from, by its tags: 'org/name', or None."""
    for prefix in ("base_model:quantized:", "base_model:"):
        for tag in tags:
            if tag.startswith(prefix) and "/" in tag[len(prefix):] and ":" not in tag[len(prefix):]:
                return tag[len(prefix):]
    return None


def license_of(tags):
    return next((t[len("license:"):] for t in tags if t.startswith("license:")), "not stated")


def q4_size(repo):
    """The size of the repository's Q4_K_M file (the quant most people run), all its parts together, in GB; None when it has none."""
    try:
        files = get("/api/models/" + urllib.parse.quote(repo, safe="/") + "?blobs=true").get("siblings", [])
    except (urllib.error.URLError, TimeoutError, ValueError):
        return None
    total = sum(f.get("size") or 0 for f in files if "q4_k_m" in f.get("rfilename", "").lower() and f.get("rfilename", "").lower().endswith(".gguf"))
    return total / 1e9 if total else None


def new_repositories(author, since):
    fields = "".join("&expand[]=" + f for f in ("downloads", "likes", "tags", "createdAt", "gated"))
    found = []
    for model in get(f"/api/models?author={urllib.parse.quote(author)}&filter=gguf&sort=createdAt&direction=-1&limit=200{fields}"):
        created = (model.get("createdAt") or "")[:10]
        if created and created >= since:
            found.append(model)
    return found


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    root = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
    parser.add_argument("--picks", default=os.path.join(root, "catalog", "picks.json"))
    parser.add_argument("--since", help="list repositories created on or after this day (default: the catalog's newest model, less three days)")
    parser.add_argument("--min-downloads", type=int, default=20000, help="how many downloads a repository from another lab needs to be listed")
    args = parser.parse_args()

    with open(args.picks, encoding="utf-8") as handle:
        picks = json.load(handle)
    models = [m for family in picks["families"] for m in family["models"]]
    have = {m["repo"].lower() for m in models}
    converters = sorted({m["repo"].split("/")[0] for m in models})
    newest = max(m["released"] for m in models)
    since = args.since or (datetime.date.fromisoformat(newest) - datetime.timedelta(days=3)).isoformat()

    try:
        # The labs the catalog carries, and the models it has under any converter's name, read from its own repositories.
        carried = set()
        for model in models:
            try:
                base = base_model(get("/api/models/" + urllib.parse.quote(model["repo"], safe="/")).get("tags", []))
            except urllib.error.HTTPError:
                base = None
            if base:
                carried.add(base.lower())
        labs = {base.split("/")[0] for base in carried}

        candidates = {}
        for converter in converters:
            for model in new_repositories(converter, since):
                tags = model.get("tags", [])
                base = base_model(tags)
                if model["id"].lower() in have or (base and base.lower() in carried):
                    continue
                if not CHAT_TAGS.intersection(tags):
                    continue
                # One line for a model two converters both published: the more downloaded copy.
                key = (base or model["id"]).lower()
                if key not in candidates or model.get("downloads", 0) > candidates[key]["downloads"]:
                    candidates[key] = {
                        "repo": model["id"], "base": base, "created": model["createdAt"][:10], "downloads": model.get("downloads", 0),
                        "likes": model.get("likes", 0), "license": license_of(tags), "gated": bool(model.get("gated")),
                    }
    except (urllib.error.URLError, TimeoutError, ValueError) as error:
        print(f"# Catalog watch\n\nThe Hub could not be read ({error}); nothing was checked.")
        return 0

    known = sorted((c for c in candidates.values() if c["base"] and c["base"].split("/")[0].lower() in {l.lower() for l in labs}), key=lambda c: -c["downloads"])
    others = sorted((c for c in candidates.values() if c not in known and c["downloads"] >= args.min_downloads), key=lambda c: -c["downloads"])[:15]

    def table(rows):
        lines = ["| Repository | Made from | Published | Downloads | Q4_K_M | License |", "| --- | --- | --- | ---: | ---: | --- |"]
        for c in rows:
            gated = " (gated)" if c["gated"] else ""
            size = q4_size(c["repo"])
            lines.append(f"| [{c['repo']}]({HUB}/{c['repo']}) | {c['base'] or 'not stated'} | {c['created']} | {c['downloads']:,} | "
                         f"{f'{size:.1f} GB' if size else 'none'} | {c['license']}{gated} |")
        return "\n".join(lines)

    print("# Catalog watch\n")
    print(f"The catalog's newest model is from {newest}. Listed here: GGUF repositories that {', '.join(converters)} have published since {since} "
          f"and that the catalog does not have. {len(candidates)} new chat models in all.\n")
    print("## From labs the catalog already carries\n")
    print(table(known) if known else "Nothing new.")
    print(f"\n## From other labs, with at least {args.min_downloads:,} downloads\n")
    print(table(others) if others else "Nothing new.")
    print("\nA model goes into the catalog after it has been loaded and tried on a real engine: add it to `catalog/picks.json`, "
          "run `tools/catalog/draft`, run the opt-in real-model test, then `tools/catalog/sign.sh`.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
