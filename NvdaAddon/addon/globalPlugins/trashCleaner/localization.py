import json
import os
from pathlib import Path

import languageHandler


LANGUAGE = "pl" if languageHandler.getLanguage().lower().replace("-", "_").split("_")[0] == "pl" else "en"
CATALOG = Path(__file__).resolve().parents[2] / "locale" / "en" / "strings.json"
MESSAGES = json.loads(CATALOG.read_text(encoding="utf-8")) if LANGUAGE == "en" else {}


def tr(message: str) -> str:
    return MESSAGES.get(message, message)


def engine_environment() -> dict[str, str]:
    return os.environ | {"TRASH_CLEANER_LANGUAGE": LANGUAGE}
