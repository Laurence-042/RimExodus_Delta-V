"""Build the relay boarding test prefab and its deck plan from the same cells."""
import argparse
from copy import deepcopy
from itertools import groupby
from pathlib import Path
import xml.etree.ElementTree as ET

from PIL import Image, ImageDraw
from build import HERE, ROOT, authoring_geometry, read_defs, validate_identities


NAME = "OdysseyBoardingPlatform"


def rectangle(x1, z1, x2, z2):
    return {(x, z) for x in range(x1, x2 + 1) for z in range(z1, z2 + 1)}


def pos(cell):
    return f"({cell[0]}, 0, {cell[1]})"


def build_platform(data):
    defs, parents, *_ = read_defs(data)
    _, _, footprint, _, _ = authoring_geometry(defs, parents)
    prototypes = {entry.findtext("def"): entry for entry in ET.parse(
        ROOT / "Common/Prefabs/Sector/Stations/SectorWeaponRelay.xml").findall("thingStates/li")}
    control = rectangle(12, 9, 24, 18)
    service = rectangle(1, 11, 7, 17)
    roofs = control | service
    antenna = rectangle(14, 22, 22, 28)
    berth = rectangle(25, 12, 38, 15) | rectangle(34, 10, 38, 17)
    array = rectangle(12, 0, 21, 5)
    deck = roofs | antenna | berth | array | rectangle(17, 6, 18, 21) | rectangle(8, 13, 11, 15)
    records, occupied = [], set()

    def add(name, x, z, rot=0):
        _, root, cells = footprint(name, x, z, rot)
        assert cells <= deck and (name == "HiddenConduit" or not cells & occupied), (name, root, cells & occupied)
        if name != "HiddenConduit":
            occupied.update(cells)
        records.append((name, tuple(root), rot, cells))

    doors = {(12, 14), (24, 14), (17, 18), (17, 9), (7, 14)}
    port = (1, 14)
    for room in (control, service):
        for x, z in sorted(room):
            if any(neighbor not in room for neighbor in ((x-1,z), (x+1,z), (x,z-1), (x,z+1))):
                if (x,z) == port:
                    add("DeltaV_DockingPort", x, z, 3)
                else:
                    add("Door" if (x,z) in doors else "GravshipHull", x, z)
    add("MechRelay", 17, 24)
    add("PilotConsole", 14, 15)
    add("CommsConsole", 19, 15)
    add("OxygenPump", 13, 10)
    add("Heater", 22, 10)
    add("StandingLamp", 20, 10)
    add("Battery", 3, 12)
    add("Heater", 5, 16)
    add("OxygenPump", 2, 16)
    add("SolarGenerator", 12, 1)
    add("SolarGenerator", 18, 1)
    wiring = rectangle(17, 3, 17, 17) | rectangle(2, 14, 22, 14) | rectangle(13, 3, 20, 3)
    for x, z in sorted(wiring):
        add("HiddenConduit", x, z)

    blocked = set().union(*(cells for name, _, _, cells in records
                            if name not in ("HiddenConduit", "Door", "DeltaV_DockingPort")))
    approach = (36, 14)
    reachable, pending = {approach}, [approach]
    while pending:
        x, z = pending.pop()
        for neighbor in ((x-1,z), (x+1,z), (x,z-1), (x,z+1)):
            if neighbor in deck and neighbor not in blocked and neighbor not in reachable:
                reachable.add(neighbor)
                pending.append(neighbor)
    assert (doors | {port, (15, 12), (4, 15), (17, 22), (17, 4)}) <= reachable

    xml = ET.Element("MapPrefab", formatVersion="2")
    ET.SubElement(xml, "name").text = NAME
    native = ET.SubElement(xml, "prefab")
    ET.SubElement(native, "defName").text = "MapPrefab_" + NAME
    ET.SubElement(native, "size").text = "(39, 29)"
    rects = ET.SubElement(ET.SubElement(ET.SubElement(native, "terrain"), "MetalTile"), "rects")
    for z in sorted({z for _, z in deck}):
        xs = sorted(x for x, row in deck if row == z)
        for _, run in groupby(enumerate(xs), lambda pair: pair[1] - pair[0]):
            row = [x for _, x in run]
            ET.SubElement(rects, "li").text = f"({row[0]},{z},{row[-1]},{z})"
    states = ET.SubElement(xml, "thingStates")
    for index, (name, root, rot, _) in enumerate(records):
        if name == "MechRelay":
            entry = ET.fromstring("<li><def>MechRelay</def><pos/><rotation/><hitPoints>-1</hitPoints><stackCount>1</stackCount>"
                "<state><saveable Class='Building_MechRelay'><def>MechRelay</def><id/><pos/><rot/>"
                "<inert>True</inert></saveable></state></li>")
        else:
            entry = deepcopy(prototypes[name])
        state = entry.find("state/saveable")
        for node, tag, value in ((entry,"pos",pos(root)), (entry,"rotation",str(rot)),
                                 (state,"pos",pos(root)), (state,"rot",str(rot)),
                                 (state,"id",name + str(680000 + index))):
            node.find(tag).text = value
        states.append(entry)
    for tag, cells, definition in (("foundations", deck, "Substructure"), ("roofs", roofs, "RoofConstructed")):
        group = ET.SubElement(xml, tag)
        for cell in sorted(cells):
            entry = ET.SubElement(group, "li")
            ET.SubElement(entry, "pos").text = pos(cell)
            ET.SubElement(entry, "def").text = definition
    env = ET.SubElement(ET.SubElement(xml, "environment"), "li")
    ET.SubElement(env, "temperature").text = "21"
    ET.SubElement(env, "vacuum").text = "0"
    for group, cells in ((ET.SubElement(env, "cells"), roofs), (ET.SubElement(xml, "noRoof"), deck - roofs)):
        for cell in sorted(cells):
            ET.SubElement(group, "li").text = pos(cell)
    validate_identities(xml)
    ET.indent(xml)
    destination = ROOT / "Common/Prefabs/Templates" / (NAME + ".xml")
    ET.ElementTree(xml).write(destination, encoding="utf-8", xml_declaration=True)

    image = Image.new("RGB", (888, 748), "#101923")
    draw = ImageDraw.Draw(image)
    draw.text((28, 15), "ORBITAL RELAY   /   BOARDING TEST PLATFORM", fill="#f2f3ee")
    def box(cell):
        x, z = cell
        return (32+x*21, 48+(28-z)*21, 52+x*21, 68+(28-z)*21)
    for cell in deck:
        draw.rectangle(box(cell), fill="#40656f" if cell in roofs else "#384550", outline="#26343f")
    for name, _, _, cells in records:
        if name == "HiddenConduit":
            continue
        boxes = [box(c) for c in cells]
        bounds = (min(b[0] for b in boxes), min(b[1] for b in boxes), max(b[2] for b in boxes), max(b[3] for b in boxes))
        color = {"GravshipHull":"#83939a","Door":"#d9b579","DeltaV_DockingPort":"#f4cf80",
                 "SolarGenerator":"#6587ab","MechRelay":"#b77a66"}.get(name, "#93b8ac")
        draw.rectangle(bounds, fill=color, outline="#293740")
    for x, z, label in ((15,29,"RELAY ARRAY"),(1,19,"SERVICE LOCK"),(11,20,"CONTROL ROOM"),
                         (29,18,"OPEN BERTH"),(12,6,"SOLAR WING")):
        px, py, *_ = box((x, z))
        draw.text((px, py), label, fill="#f5f1de")
    draw.text((32, 686), "Blue-green deck: constructed roof     |     Slate deck: open to space     |     Gold: airlock / door", fill="#c8dedc")
    draw.text((32, 710), f"North up    /    39 x 29 cells    /    {len(deck)} foundation cells    /    {len(roofs)} roof cells", fill="#a8bbc5")
    image.save(HERE / (NAME + ".png"))
    print(f"{destination.name}: {len(records)} things, {len(deck)} foundations, {len(roofs)} roof cells")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--data", type=Path, default=Path("D:/SteamLibrary/steamapps/common/RimWorld/Data"))
    build_platform(parser.parse_args().data)
