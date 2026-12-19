"""Discover localization candidates using UI resource families and scene dependencies."""

from collections import defaultdict
from pathlib import PurePosixPath
import re


SCENE_FAMILIES = {"scene", "prefab"}
NON_IMAGE_UI = SCENE_FAMILIES | {"material", "mesh", "shader", "font", "animation"}
PAGE_TYPES = re.compile(
    r"event|attendance|pass|shop|pkg|charge|premium|vending|magicallock|"
    r"armory|dungeon|quest|request|commission|mission|proofarena|schedul|calendar|"
    r"lobby|raid|ticket|elite|valhalla|moonlightpub", re.IGNORECASE,
)


def ui_family(name):
    # Both ui_prefab.npk and ui_prefab_dialog.npk hold serialized labels.
    if name.startswith("ui_") and name.endswith(".npk") and not name.endswith(".unity.npk"):
        return name[3:-4].partition("_")[0]
    return None


def is_search_image(name):
    """Let the Unity layout, not a list of individual event names, decide."""
    return (name.endswith(".npk") and not name.endswith(".unity.npk") and (
        name.startswith("ui_") and ui_family(name) not in NON_IMAGE_UI
        or name.startswith("sprite_ui_")
        or name.startswith("sprite_ugui_") and "spine" not in name))


def is_image_resource(name):
    """Item atlases participate by explicit selection only."""
    return (is_search_image(name) or name.startswith("sprite_item_") and
            name.endswith(".npk") and not name.endswith(".unity.npk"))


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
                    if asset in resources and is_image_resource(asset):
                        candidates[asset].add(name)
        except (OSError, ValueError, RuntimeError, NotImplementedError, IndexError):
            continue
    return {resources[name].name: sorted(origins) for name, origins in sorted(candidates.items())}
