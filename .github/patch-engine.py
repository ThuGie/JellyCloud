"""Add the Kotlin Compose ABI fields missing from the pinned headless engine."""
from pathlib import Path
import struct
import sys
from zipfile import ZipFile

def u2(data, offset):
    return struct.unpack_from(">H", data, offset)[0]

def add_stability_field(data):
    if data[:4] != bytes.fromhex("cafebabe"):
        raise ValueError("Invalid JVM class")
    count = u2(data, 8)
    pool = {}
    cursor = 10
    index = 1
    while index < count:
        tag = data[cursor]
        cursor += 1
        if tag == 1:
            length = u2(data, cursor)
            cursor += 2
            pool[index] = data[cursor:cursor + length]
            cursor += length
        else:
            cursor += {
                3: 4, 4: 4, 5: 8, 6: 8, 7: 2, 8: 2, 9: 4, 10: 4, 11: 4, 12: 4,
                15: 3, 16: 2, 17: 4, 18: 4, 19: 2, 20: 2,
            }[tag]
            if tag in (5, 6):
                index += 1
        index += 1
    pool_end = cursor
    field_count_pos = pool_end + 8 + 2 * u2(data, pool_end + 6)
    field_count = u2(data, field_count_pos)
    cursor = field_count_pos + 2
    for _ in range(field_count):
        if pool.get(u2(data, cursor + 2)) == b"$stable":
            return data
        attributes = u2(data, cursor + 6)
        cursor += 8
        for _ in range(attributes):
            cursor += 6 + struct.unpack_from(">I", data, cursor + 2)[0]

    # public static final int, with the JVM's default value of zero.
    field = struct.pack(">HHHH", 0x0019, count, count + 1, 0)
    constants = b"\x01\x00\x07$stable\x01\x00\x01I"
    return (data[:8] + struct.pack(">H", count + 2) + data[10:pool_end] + constants
            + data[pool_end:field_count_pos] + struct.pack(">H", field_count + 1)
            + data[field_count_pos + 2:cursor] + field + data[cursor:])

def patch_jar(path, targets):
    temp = path.with_suffix(".patched")
    try:
        with ZipFile(path) as original, ZipFile(temp, "w") as patched:
            entries = set(original.namelist())
            if not targets <= entries:
                raise ValueError(f"Expected classes missing in {path.name}")
            for info in original.infolist():
                data = original.read(info)
                if info.filename in targets:
                    data = add_stability_field(data)
                patched.writestr(info, data)
        temp.replace(path)
    finally:
        temp.unlink(missing_ok=True)

engine = Path(sys.argv[1])
patch_jar(engine / "app-shims.jar", {"com/lagradost/cloudstream3/plugins/Plugin.class"})
