"""Discover localization candidates using UI resource families and scene dependencies."""

from collections import defaultdict
from pathlib import PurePosixPath
import re


ATLAS_PREFIXES = ("ui_atlas_", "sprite_item_", "sprite_ui_", "ui_rawimage_")
SEARCH_PREFIXES = ("ui_atlas_", "sprite_ui_")
PAGE_TYPES = re.compile(
    r"event|attendance|pass|shop|pkg|charge|premium|vending|magicallock|"
    r"armory|dungeon|quest|request|commission|mission|proofarena|schedul|calendar|"
    r"lobby|raid|ticket|elite|valhalla|moonlightpub", re.IGNORECASE,
)


def is_search_image(name):
    return name.startswith(SEARCH_PREFIXES) or name.startswith("ui_rawimage_") and PAGE_TYPES.search(name) is not None


def discover_ui_images(root, load_bundle):
    """An image can qualify by family or by being referenced by a UI scene."""
    resources = {path.name.lower(): path for path in root.glob("*.npk") if path.is_file()}
    candidates = defaultdict(set)
    for name in resources:
        if is_search_image(name):
            candidates[name].add("ui-image-family")
    for name, file in resources.items():
        if not name.startswith("ui_scene_") or not PAGE_TYPES.search(name):
            continue
        try:
            env = load_bundle(str(file))
            for obj in env.objects:
                if obj.type.name != "AssetBundle":
                    continue
                for dependency in obj.read().m_Dependencies or []:
                    asset = PurePosixPath(dependency.lower()).as_posix().replace("/", "_")
                    if asset in resources and asset.startswith(ATLAS_PREFIXES + ("ui_rawimage_",)):
                        candidates[asset].add(name)
        except (OSError, ValueError, RuntimeError, NotImplementedError, IndexError):
            continue
    return {resources[name].name: sorted(origins) for name, origins in sorted(candidates.items())}
