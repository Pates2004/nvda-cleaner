import calendar
from dataclasses import dataclass
from datetime import datetime
import json
import math
import ntpath
import os
from pathlib import Path
import re
from tempfile import NamedTemporaryFile


STARTUP = "startup"
NEVER = "never"
STATE_FILE = "schedule.json"
ADDON_DIR = Path(__file__).resolve().parents[2]
CATALOG = json.loads((ADDON_DIR / "cleanup-targets.json").read_text(encoding="utf-8"))
TARGETS = tuple((entry["Id"], entry["Label"]) for entry in CATALOG["Targets"])
ALL_TARGETS = tuple(key for key, _ in TARGETS)
DEFAULT_TARGETS = tuple(entry["Id"] for entry in CATALOG["Targets"] if entry.get("Default"))
AGES = tuple((entry["Days"], entry["Label"]) for entry in CATALOG["AgeOptions"])
DEFAULT_MANUAL_AGE = CATALOG["DefaultManualAgeDays"]
DEFAULT_AUTOMATIC_AGE = CATALOG["DefaultAutomaticAgeDays"]


def is_location_id(value) -> bool:
    return isinstance(value, str) and re.fullmatch(r"loc:[0-9a-f]{64}", value) is not None


def read_description(data) -> str:
    value = data.get("description")
    if value is None:
        return ""
    if not isinstance(value, str):
        raise ValueError("Invalid description")
    return value.strip()


def describe_path(path: str, description: str) -> str:
    return f"{description} — {path}" if description else path


@dataclass(frozen=True)
class ExcludedPath:
    path: str
    description: str = ""

    @property
    def label(self) -> str:
        return describe_path(self.path, self.description)

    @classmethod
    def read(cls, data) -> "ExcludedPath":
        if isinstance(data, str):
            data = {"path": data}
        if not isinstance(data, dict):
            raise ValueError("Invalid exception entry")
        path = data.get("path")
        if not isinstance(path, str) or not re.fullmatch(r'[A-Za-z]:[\\/][^<>:"|?*\x00-\x1f]+', path):
            raise ValueError("Invalid exception path")
        absolute = ntpath.normpath(path)
        if len(absolute) <= 3:
            raise ValueError("An exception must be inside a drive")
        return cls(absolute, read_description(data))

    def to_json(self) -> dict:
        return {"path": self.path, "description": self.description}


def read_exclusions(values) -> tuple[ExcludedPath, ...]:
    if not isinstance(values, list):
        raise ValueError("Invalid exceptions")
    paths = {}
    for data in values:
        item = ExcludedPath.read(data)
        paths.setdefault(item.path.casefold(), item)
    return tuple(paths.values())


@dataclass(frozen=True)
class Interval:
    key: str
    label: str
    seconds: int = 0
    months: int = 0

    def after(self, timestamp: float) -> float | None:
        if self.months:
            local = datetime.fromtimestamp(timestamp)
            year, month = divmod(local.year * 12 + local.month - 1 + self.months, 12)
            month += 1
            day = min(local.day, calendar.monthrange(year, month)[1])
            return local.replace(year=year, month=month, day=day).timestamp()
        return timestamp + self.seconds if self.seconds else None


INTERVALS = (
    Interval(NEVER, "Nigdy"),
    Interval(STARTUP, "Przy każdym uruchomieniu NVDA"),
    Interval("m1", "Co minutę", 60),
    *(Interval(f"m{n}", f"Co {n} min", n * 60) for n in (2, 3, 4, 5, 10, 15, 20, 25, 30, 35, 40, 45, 50, 55)),
    Interval("m60", "Co godzinę", 3600),
    Interval("m90", "Co półtorej godziny", 5400),
    Interval("m120", "Co 2 godziny", 7200),
    Interval("m150", "Co 2 i pół godziny", 9000),
    *(Interval(f"m{n * 60}", f"Co {n} godz.", n * 3600) for n in (3, 4, 5, 10, 12, 15, 20)),
    Interval("d1", "Codziennie", 86400),
    *(Interval(f"d{n}", f"Co {n} dni", n * 86400) for n in (2, 3, 4, 5, 6)),
    Interval("d7", "Co tydzień", 7 * 86400),
    Interval("mo1", "Co miesiąc", months=1),
    *(Interval(f"mo{n}", f"Co {n} mies.", months=n) for n in range(2, 12)),
    Interval("mo12", "Co rok", months=12),
)
BY_KEY = {interval.key: interval for interval in INTERVALS}


MODES = (
    ("all", "Cała zawartość"),
    ("folders", "Tylko zawartość podfolderów"),
)


@dataclass(frozen=True)
class CustomFolder:
    id: str
    path: str
    mode: str
    description: str = ""

    @property
    def label(self) -> str:
        return f"{describe_path(self.path, self.description)} — {dict(MODES)[self.mode]}"

    @classmethod
    def read(cls, data) -> "CustomFolder":
        if not isinstance(data, dict):
            raise ValueError("Invalid custom folder")
        key, path, mode = (data.get(field) for field in ("id", "path", "mode"))
        if (not isinstance(key, str) or not re.fullmatch(r"custom:[0-9a-f]{32}", key)
                or not isinstance(path, str) or not re.match(r"[A-Za-z]:[\\/].", path)
                or not isinstance(mode, str) or mode not in dict(MODES)):
            raise ValueError("Invalid custom folder")
        return cls(key, path, mode, read_description(data))

    def to_json(self) -> dict:
        return {"id": self.id, "path": self.path, "mode": self.mode, "description": self.description}


@dataclass(frozen=True)
class Selection:
    targets: tuple[str, ...] = DEFAULT_TARGETS
    age_days: int = DEFAULT_MANUAL_AGE

    @classmethod
    def read(cls, data, available=ALL_TARGETS, *, default_age=DEFAULT_MANUAL_AGE) -> "Selection":
        if not isinstance(data, dict):
            raise ValueError("Invalid cleanup selection")
        selected = data.get("targets", list(DEFAULT_TARGETS))
        if not isinstance(selected, list) or not all(isinstance(item, str) for item in selected):
            raise ValueError("Invalid cleanup targets")
        if any(key not in available and not is_location_id(key) for key in selected):
            raise ValueError("Unknown cleanup targets")
        age_days = data.get("ageDays", default_age)
        if type(age_days) is not int or age_days not in {days for days, _ in AGES}:
            raise ValueError("Invalid minimum age")
        return cls(tuple(dict.fromkeys(selected)), age_days)

    def to_json(self) -> dict:
        return {"targets": self.targets, "ageDays": self.age_days}


@dataclass(frozen=True)
class Reporting:
    show_summary: bool = False
    auto_save: bool = False
    ask_to_save: bool = False
    log_errors: bool = True
    ask_to_save_log: bool = False
    include_preserved_folders: bool = False

    @property
    def enabled(self) -> bool:
        return self.show_summary or self.auto_save or self.ask_to_save

    @classmethod
    def read(cls, data) -> "Reporting":
        if not isinstance(data, dict):
            raise ValueError("Invalid report settings")
        options = [data.get(key, False) for key in ("showSummary", "autoSave", "askToSave")]
        options.extend((data.get("logErrors", True), data.get("askToSaveLog", False),
                        data.get("includePreservedFolders", False)))
        if any(type(value) is not bool for value in options):
            raise ValueError("Invalid report option")
        return cls(*options)

    def to_json(self) -> dict:
        return {"showSummary": self.show_summary, "autoSave": self.auto_save, "askToSave": self.ask_to_save,
                "logErrors": self.log_errors, "askToSaveLog": self.ask_to_save_log,
                "includePreservedFolders": self.include_preserved_folders}


UPDATE_FREQUENCIES = (
    (0, "Nigdy"), (1, "Co godzinę"), (2, "Co 2 godziny"), (3, "Co 3 godziny"), (4, "Co 4 godziny"),
    *((hours, f"Co {hours} godzin") for hours in range(5, 13)), (24, "Co 1 dzień"),
)


@dataclass(frozen=True)
class UpdatePreferences:
    hours: int = 1
    on_startup: bool = True

    @classmethod
    def read(cls, data) -> "UpdatePreferences":
        if not isinstance(data, dict):
            raise ValueError("Invalid update settings")
        hours = data.get("hours", 1)
        on_startup = data.get("onStartup", True)
        if (type(hours) is not int or hours not in dict(UPDATE_FREQUENCIES) or type(on_startup) is not bool):
            raise ValueError("Invalid update option")
        return cls(hours, on_startup)

    def to_json(self) -> dict:
        return {"hours": self.hours, "onStartup": self.on_startup}


@dataclass(frozen=True)
class Schedule:
    key: str
    due: float | None = None
    manual: Selection = Selection()
    automatic: Selection = Selection(age_days=DEFAULT_AUTOMATIC_AGE)
    custom: tuple[CustomFolder, ...] = ()
    hidden: tuple[str, ...] = ()
    exclusions: tuple[ExcludedPath, ...] = ()
    reporting: Reporting = Reporting()
    updates: UpdatePreferences = UpdatePreferences()
    repair_permissions: bool = False
    remove_broken_junctions: bool = True

    @classmethod
    def starting_at(cls, key: str, now: float,
                    manual: Selection, automatic: Selection,
                    custom: tuple[CustomFolder, ...] = (), hidden: tuple[str, ...] = (),
                    exclusions: tuple[ExcludedPath, ...] = (), reporting: Reporting = Reporting(),
                    updates: UpdatePreferences = UpdatePreferences(), repair_permissions: bool = False,
                    remove_broken_junctions: bool = True) -> "Schedule":
        return cls(key, BY_KEY[key].after(now), manual, automatic, custom, hidden, exclusions, reporting,
                   updates, repair_permissions, remove_broken_junctions)

    @classmethod
    def read(cls, path: Path) -> "Schedule":
        try:
            data = json.loads(path.read_text(encoding="utf-8"))
        except FileNotFoundError:
            return cls(NEVER)
        if not isinstance(data, dict) or not isinstance(data.get("interval"), str):
            raise ValueError("Invalid schedule format")
        key = data["interval"]
        if key not in BY_KEY:
            raise ValueError("Invalid schedule interval")
        due = data.get("due")
        stored_custom = data.get("customFolders", [])
        stored_hidden = data.get("hiddenTargets", [])
        if not isinstance(stored_custom, list) or not isinstance(stored_hidden, list):
            raise ValueError("Invalid cleanup catalog")
        custom = tuple(CustomFolder.read(item) for item in stored_custom)
        if (len({item.id for item in custom}) != len(custom)
                or len({item.path.casefold() for item in custom}) != len(custom)):
            raise ValueError("Repeated custom folders")
        if not all(isinstance(item, str) and (item in ALL_TARGETS or is_location_id(item)) for item in stored_hidden):
            raise ValueError("Invalid hidden targets")
        hidden = tuple(dict.fromkeys(stored_hidden))
        available = ALL_TARGETS + tuple(item.id for item in custom)
        legacy = {"targets": data.get("targets", list(DEFAULT_TARGETS))}
        manual = Selection.read(data.get("manual", legacy), available)
        automatic = Selection.read(data.get("automatic", legacy), available, default_age=DEFAULT_AUTOMATIC_AGE)
        manual = Selection(tuple(key for key in manual.targets if key not in hidden), manual.age_days)
        automatic = Selection(tuple(key for key in automatic.targets if key not in hidden), automatic.age_days)
        exclusions = read_exclusions(data.get("exclusions", []))
        reporting = Reporting.read(data.get("reporting", {}))
        updates = UpdatePreferences.read(data.get("updates", {}))
        repair = data.get("repairPermissions", False)
        if type(repair) is not bool:
            raise ValueError("Invalid NTFS permission option")
        remove_broken_junctions = data.get("removeBrokenJunctions", True)
        if type(remove_broken_junctions) is not bool:
            raise ValueError("Invalid broken junction option")
        if key in (STARTUP, NEVER):
            due = None
        elif type(due) not in (int, float) or not 0 < due < 253402300800 or not math.isfinite(due):
            raise ValueError("Invalid schedule deadline")
        return cls(key, due, manual, automatic, custom, hidden, exclusions, reporting, updates, repair,
                   remove_broken_junctions)

    def write(self, path: Path) -> None:
        temporary = None
        try:
            with NamedTemporaryFile(mode="w", encoding="utf-8", dir=path.parent, delete=False) as file:
                temporary = Path(file.name)
                json.dump({
                    "interval": self.key,
                    "due": self.due,
                    "manual": self.manual.to_json(),
                    "automatic": self.automatic.to_json(),
                    "customFolders": [folder.to_json() for folder in self.custom],
                    "hiddenTargets": self.hidden,
                    "exclusions": [item.to_json() for item in self.exclusions],
                    "reporting": self.reporting.to_json(),
                    "updates": self.updates.to_json(),
                    "repairPermissions": self.repair_permissions,
                    "removeBrokenJunctions": self.remove_broken_junctions,
                }, file)
            os.replace(temporary, path)
        finally:
            if temporary is not None:
                temporary.unlink(missing_ok=True)
