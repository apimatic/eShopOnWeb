"""Starts the PublicApi: `uv run python -m public_api`, on http://127.0.0.1:5099 unless HOST and PORT
(or --host and --port) say otherwise. The API's own documentation is at /docs."""

import argparse
import os

import uvicorn

from public_api.app import create_app


def main(argv: list[str] | None = None) -> None:
    parser = argparse.ArgumentParser(prog="python -m public_api", description=__doc__)
    parser.add_argument("--host", default=os.environ.get("HOST", "127.0.0.1"))
    parser.add_argument("--port", type=int, default=int(os.environ.get("PORT", "5099")))
    args = parser.parse_args(argv)
    uvicorn.run(create_app(), host=args.host, port=args.port)


if __name__ == "__main__":
    main()
