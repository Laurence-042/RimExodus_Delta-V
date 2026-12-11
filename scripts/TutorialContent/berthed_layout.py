"""Compose existing tutorial prefabs without changing their independently usable sources."""
import re
import xml.etree.ElementTree as ET
from PIL import Image, ImageDraw

SCENES = {
    'ArrivalWithTrainingShip': ('ArrivalStation', 'TrainingShip'),
    'ShipyardWithPrototypeShip': ('Shipyard', 'PrototypeShip'),
}


def numbers(value):
    return tuple(map(int, re.findall(r'-?\d+', value)))


def cell(value):
    x, _, z = numbers(value)
    return x, z


def text_cell(pos):
    return f'({pos[0]}, 0, {pos[1]})'


def field(node, key, value):
    old = node.find(key)
    if old is None:
        old = ET.SubElement(node, key)
    old.text = str(value)
    return old


def build(data, name, root, here, read_defs, authoring_geometry, validate_identities):
    sources = [root / 'Common/Prefabs/Tutorial' / (part + '.xml') for part in SCENES[name]]
    originals = [path.read_bytes() for path in sources]
    parts = [ET.fromstring(content) for content in originals]
    entries = [part.findall('thingStates/li') for part in parts]
    ship_port = next(e for e in entries[1] if e.findtext('def') == 'DeltaV_DockingPort' and e.findtext('rotation') == '3')
    if name == 'ArrivalWithTrainingShip':
        host_port = max((e for e in entries[0] if e.findtext('def') == 'Door'), key=lambda e: cell(e.findtext('pos'))[0])
    else:
        host_port = next(e for e in entries[0] if e.findtext('def') == 'DeltaV_DockingPort' and e.findtext('rotation') == '1')
    hx, hz = cell(host_port.findtext('pos'))
    sx, sz = cell(ship_port.findtext('pos'))
    offsets = [(0, 0), (hx + 4 - sx, hz - sz)]
    lower = tuple(min(0, offsets[1][axis]) for axis in range(2))
    offsets = [(x - lower[0], z - lower[1]) for x, z in offsets]
    sizes = [numbers(part.findtext('prefab/size')) for part in parts]
    width, height = (max(size[a] + offset[a] for size, offset in zip(sizes, offsets)) for a in range(2))
    result = ET.Element('MapPrefab', formatVersion='2')
    field(result, 'name', name)
    prefab = ET.SubElement(result, 'prefab')
    field(prefab, 'defName', 'MapPrefab_' + name)
    field(prefab, 'size', f'({width}, {height})')
    terrain = ET.SubElement(prefab, 'terrain')
    containers = {tag: ET.SubElement(result, tag) for tag in ('thingStates', 'foundations', 'roofs', 'environment', 'noRoof')}
    records = []
    defs, parents, *_ = read_defs(data)
    prop, *_ = authoring_geometry(defs, parents)
    occupied_parts = []
    next_id = 1200000
    for part, offset in zip(parts, offsets):
        dx, dz = offset
        # Scope reference remapping to one component, including nested guns and Verb IDs.
        renames = {}
        for state in part.findall('thingStates/li/state/saveable'):
            for node in state.iter():
                if node.find('def') is not None and node.find('id') is not None:
                    old = node.findtext('id')
                    if old in renames:
                        raise ValueError('Duplicate source identity: ' + old)
                    renames[old] = re.sub(r'\d+$', str(next_id), old)
                    next_id += 1
        pattern = re.compile('(?:' + '|'.join(re.escape(k) for k in sorted(renames, key=len, reverse=True)) + r')(?!\d)')
        for node in part.iter():
            if node.text:
                node.text = pattern.sub(lambda match: renames[match.group()], node.text)
        for layer in part.findall('prefab/terrain/*'):
            for rect in layer.findall('rects/li'):
                x1, z1, x2, z2 = numbers(rect.text)
                rect.text = f'({x1+dx},{z1+dz},{x2+dx},{z2+dz})'
            terrain.append(layer)
        occupied = set()
        for entry in part.findall('thingStates/li'):
            x, z = cell(entry.findtext('pos'))
            field(entry, 'pos', text_cell((x+dx, z+dz)))
            # Inner Scribe coordinates stay in the source frame; the shared importer rebases ports.
            definition = entry.findtext('def')
            rotation = int(entry.findtext('rotation', '0'))
            w, h = numbers(prop(definition, 'size', '(1,1)'))
            if rotation % 2:
                w, h = h, w
            ax, az = [(0, 0), (0, -1), (-1, -1), (-1, 0)][rotation]
            left = x+dx - (w-1)//2 + (ax if w % 2 == 0 else 0)
            bottom = z+dz - (h-1)//2 + (az if h % 2 == 0 else 0)
            cells = {(a, b) for a in range(left, left+w) for b in range(bottom, bottom+h)}
            if not all(0 <= a < width and 0 <= b < height for a, b in cells):
                raise ValueError('Out-of-bounds footprint: ' + definition)
            occupied.update(cells)
            records.append((definition, cells))
            containers['thingStates'].append(entry)
        occupied_parts.append(occupied)
        for tag, selector in [('foundations', 'pos'), ('roofs', 'pos'), ('environment', 'cells/li'), ('noRoof', '.')]:
            for entry in part.findall(tag + '/li'):
                for pos in entry.findall(selector):
                    x, z = cell(pos.text)
                    pos.text = text_cell((x+dx, z+dz))
                containers[tag].append(entry)
    if occupied_parts[0] & occupied_parts[1]:
        raise ValueError('Component footprints overlap')
    face = cell(host_port.findtext('pos'))
    port_pos = cell(ship_port.findtext('pos'))
    channel = [(face[0]+i, face[1]) for i in range(1, 4)]
    if any(c in occupied_parts[0] or c in occupied_parts[1] for c in channel):
        raise ValueError('Occupied docking passage')
    state = ship_port.find('state/saveable')
    source_pos = cell(state.findtext('pos'))
    source_min = (source_pos[0]-port_pos[0], source_pos[1]-port_pos[1])
    def source_cell(c):
        return text_cell((c[0]+source_min[0], c[1]+source_min[1]))
    field(state, 'channelFace', source_cell(face))
    old = state.find('channelCells')
    if old is not None:
        state.remove(old)
    saved_cells = ET.SubElement(state, 'channelCells')
    channel_terrain = ET.SubElement(terrain, 'DeltaV_DockingChannel')
    rects = ET.SubElement(channel_terrain, 'rects')
    passage_health = int(prop('DeltaV_DockingPassage', 'statBases/MaxHitPoints'))
    for c in channel:
        ET.SubElement(saved_cells, 'li').text = source_cell(c)
        ET.SubElement(rects, 'li').text = f'({c[0]},{c[1]},{c[0]},{c[1]})'
        entry = ET.SubElement(containers['thingStates'], 'li')
        for key, value in [('def', 'DeltaV_DockingPassage'), ('pos', text_cell(c)), ('rotation', 3), ('hitPoints', passage_health), ('stackCount', 1)]:
            field(entry, key, value)
        passage = ET.SubElement(ET.SubElement(entry, 'state'), 'saveable', Class='DeltaV.Building_DockingChannel')
        for key, value in [('def', 'DeltaV_DockingPassage'), ('id', 'DeltaV_DockingPassage'+str(next_id)), ('pos', text_cell(c)), ('rot', 3), ('health', passage_health), ('dockingPort', 'Thing_' + state.findtext('id'))]:
            field(passage, key, value)
        next_id += 1
        records.append(('DeltaV_DockingPassage', {c}))
    validate_identities(result)
    ET.indent(result)
    destination = root / 'Common/Prefabs/Tutorial' / (name + '.xml')
    ET.ElementTree(result).write(destination, encoding='utf-8', xml_declaration=True)
    scale, pad = 10, 25
    image = Image.new('RGB', (width*scale+2*pad, height*scale+2*pad+35), '#101822')
    draw = ImageDraw.Draw(image)
    for definition, cells in records:
        if definition == 'HiddenConduit':
            continue
        xs, zs = zip(*cells)
        color = '#efb85c' if definition == 'DeltaV_DockingPassage' else '#73bfb4' if definition == 'PilotConsole' else '#879aa9'
        draw.rectangle((pad+min(xs)*scale, pad+(height-1-max(zs))*scale, pad+(max(xs)+1)*scale-1, pad+(height-min(zs))*scale-1), fill=color)
    draw.text((pad, height*scale+pad+10), f'{name} | {width} x {height} | North up | passage: gold', fill='white')
    image.save(here / (name + '.png'))
    assert all(path.read_bytes() == original for path, original in zip(sources, originals))
    print(f'PASS {name}: {len(records)} instances, 3 linked passage segments; source prefabs unchanged')
