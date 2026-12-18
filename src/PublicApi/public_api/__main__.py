"""Starts the PublicApi: `uv run python -m public_api`, on http://127.0.0.1:5099 unless HOST and PORT
(or --host and --port) say otherwise. The API's own documentation is at /docs."""

import argparse

import uvicorn

from public_api.app import create_app
from public_api.settings import Settings


def main(argv: list[str] | None = None) -> None:
    settings = Settings()
    parser = argparse.ArgumentParser(prog="python -m public_api", description=__doc__)
    parser.add_argument("--host", default=settings.host)
    parser.add_argument("--port", type=int, default=settings.port)
    args = parser.parse_args(argv)
    uvicorn.run(create_app(settings), host=args.host, port=args.port)


if __name__ == "__main__":
    main()
