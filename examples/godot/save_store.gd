# Target: Godot 4.8, GDScript. Status: syntax-checked with gdparse only; not run in the editor.
# Use: copy to res://, call SaveStore.save("slot1", data) and SaveStore.load_slot("slot1") from an autoload.
# Data-only: a Dictionary of JSON types. No Resource, no Object, no var_to_bytes_with_objects.
# GDScript has no fsync: FileAccess.flush() is a buffer flush. Backups and checksums are the protection, not durability.
class_name SaveStore
extends RefCounted

const MAGIC := "GSV1"
const HEADER_BYTES := 4 + 4 + 4 + 32
const MAX_FILE_BYTES := 16 * 1024 * 1024
const CURRENT_SCHEMA := 2

static func _path(slot: String, suffix: String) -> String:
	# Slot names come from code, never from the player.
	assert(slot.is_valid_filename() and slot.length() <= 48)
	return "user://%s%s" % [slot, suffix]

static func _abs(path: String) -> String:
	return ProjectSettings.globalize_path(path)

static func _digest(schema: int, payload: PackedByteArray) -> PackedByteArray:
	var ctx := HashingContext.new()
	ctx.start(HashingContext.HASH_SHA256)
	var head := PackedByteArray()
	head.resize(4)
	head.encode_u32(0, schema)
	ctx.update(head)
	ctx.update(payload)
	return ctx.finish()

static func _encode(data: Dictionary, schema: int) -> PackedByteArray:
	var payload := JSON.stringify(data).to_utf8_buffer()
	var out := PackedByteArray()
	out.append_array(MAGIC.to_ascii_buffer())
	var fields := PackedByteArray()
	fields.resize(8)
	fields.encode_u32(0, schema)
	fields.encode_u32(4, payload.size())
	out.append_array(fields)
	out.append_array(_digest(schema, payload))
	out.append_array(payload)
	return out

# Returns {"ok": bool, "data": Dictionary, "schema": int, "error": String}. Never instantiates anything from the file.
static func _decode(bytes: PackedByteArray) -> Dictionary:
	if bytes.size() < HEADER_BYTES or bytes.size() > MAX_FILE_BYTES:
		return {"ok": false, "error": "size"}
	if bytes.slice(0, 4).get_string_from_ascii() != MAGIC:
		return {"ok": false, "error": "magic"}
	var schema := bytes.decode_u32(4)
	var length := bytes.decode_u32(8)
	if length != bytes.size() - HEADER_BYTES:
		return {"ok": false, "error": "length"}
	var payload := bytes.slice(HEADER_BYTES)
	if _digest(schema, payload) != bytes.slice(12, 44):
		return {"ok": false, "error": "checksum"}
	if schema > CURRENT_SCHEMA:
		return {"ok": false, "error": "newer", "schema": schema}
	var json := JSON.new()
	if json.parse(payload.get_string_from_utf8()) != OK or typeof(json.data) != TYPE_DICTIONARY:
		return {"ok": false, "error": "json"}
	return {"ok": true, "data": json.data, "schema": schema}

# One step per schema version, applied in order. Numbers parse as float: convert ints explicitly in validate().
static func _migrate(data: Dictionary, schema: int) -> Dictionary:
	if schema < 2:
		data["coins"] = data.get("gold", 0)
		data.erase("gold")
	return data

static func _validate(data: Dictionary) -> bool:
	var coins = data.get("coins", 0)
	if typeof(coins) != TYPE_FLOAT and typeof(coins) != TYPE_INT:
		return false
	return coins >= 0 and coins <= 1_000_000_000 and float(int(coins)) == float(coins)

static func _read(path: String) -> PackedByteArray:
	if not FileAccess.file_exists(path):
		return PackedByteArray()
	return FileAccess.get_file_as_bytes(path)

# Returns ERR_FILE_UNRECOGNIZED, and writes nothing, when the slot holds a save from a newer build.
static func save(slot: String, data: Dictionary) -> Error:
	var tmp := _path(slot, ".sav.tmp")
	var main := _path(slot, ".sav")
	var bak := _path(slot, ".bak1")
	var previous := _decode(_read(main))
	if previous.get("error", "") == "newer":
		return ERR_FILE_UNRECOGNIZED
	var bytes := _encode(data, CURRENT_SCHEMA)
	var file := FileAccess.open(tmp, FileAccess.WRITE)
	if file == null:
		return FileAccess.get_open_error()
	file.store_buffer(bytes)
	file.flush()
	var write_error := file.get_error()
	file.close()
	if write_error != OK:
		return write_error
	if _read(tmp) != bytes:  # verify what actually reached the file
		DirAccess.remove_absolute(_abs(tmp))
		return ERR_FILE_CORRUPT
	if FileAccess.file_exists(main):
		if previous["ok"]:
			# On Windows DirAccess.rename removes an existing destination first, so this is not atomic there.
			# Load() copes with main missing while tmp and bak exist, which is the only state this can leave.
			var moved := DirAccess.rename_absolute(_abs(main), _abs(bak))
			if moved != OK:
				return moved
		else:
			DirAccess.rename_absolute(_abs(main), _abs(_path(slot, ".sav.corrupt")))
	return DirAccess.rename_absolute(_abs(tmp), _abs(main))

# Returns {"status": "loaded"|"recovered"|"new"|"unusable", "data": Dictionary, "error": String}
static func load_slot(slot: String) -> Dictionary:
	var tried := []
	for suffix in [".sav", ".sav.tmp", ".bak1"]:
		var bytes := _read(_path(slot, suffix))
		if bytes.is_empty():
			continue
		var result := _decode(bytes)
		if not result["ok"]:
			if result["error"] == "newer":
				return {"status": "unusable", "error": "newer"}  # do not fall back and hide progress
			tried.append(suffix)
			continue
		var data := _migrate(result["data"], result["schema"])
		if not _validate(data):
			return {"status": "unusable", "error": "invalid"}
		return {"status": "loaded" if suffix == ".sav" else "recovered", "data": data}
	return {"status": "new" if tried.is_empty() else "unusable", "error": "no usable copy"}
