extends Control


const PUBLIC_KEY_PATH := "res://distributish_release_public.pem"

@export var base_url := "https://updates.example.com"
@export var app_id := "sample-app"
@export var channel := "stable"

@onready var _manual_button: Button = %ManualButton
@onready var _automatic_button: Button = %AutomaticButton
@onready var _parameters_button: Button = %ParametersButton
@onready var _status: Label = %Status

var _parameter_client := DistributishApkUpdaterClient.new()


func _ready() -> void:
	var public_key_pem := _load_public_key()
	if public_key_pem.is_empty():
		_set_unavailable("Release public key is missing. Add distributish_release_public.pem to the project root.")
		return

	if not DistributishApkUpdaterClient.is_available():
		_set_unavailable("Updater singleton is unavailable. Run an Android APK exported with the add-on enabled.")
		return

	var configured := DistributishApkUpdaterClient.configure(
		base_url,
		app_id,
		channel,
		public_key_pem,
	)
	if not configured:
		_set_unavailable("Updater configuration was rejected. Check the exported project settings.")
		return

	_manual_button.disabled = false
	_automatic_button.disabled = false
	_parameters_button.disabled = false
	_parameter_client.check_with_parameters_completed.connect(_on_check_with_parameters_completed)
	_status.text = "Updater configured for %s on the %s channel." % [app_id, channel]


func _load_public_key() -> String:
	if not FileAccess.file_exists(PUBLIC_KEY_PATH):
		return ""
	return FileAccess.get_file_as_string(PUBLIC_KEY_PATH).strip_edges()


func _set_unavailable(message: String) -> void:
	_manual_button.disabled = true
	_automatic_button.disabled = true
	_parameters_button.disabled = true
	_status.text = message


func _on_manual_button_pressed() -> void:
	var accepted := DistributishApkUpdaterClient.check_manually()
	_status.text = (
		"Manual update check accepted."
		if accepted
		else "Manual update check was not accepted."
	)


func _on_automatic_button_pressed() -> void:
	var accepted := DistributishApkUpdaterClient.check_automatically()
	_status.text = (
		"Automatic update check accepted."
		if accepted
		else "Automatic update check was not accepted."
	)


func _on_parameters_button_pressed() -> void:
	var accepted := _parameter_client.check_with_parameters()
	_status.text = (
		"Parameter check accepted."
		if accepted
		else "Parameter check was not accepted."
	)


func _on_check_with_parameters_completed(
	status: String,
	build: int,
	parameters: Dictionary,
) -> void:
	_status.text = "%s; build=%d; parameters=%s" % [
		status,
		build,
		JSON.stringify(parameters),
	]
