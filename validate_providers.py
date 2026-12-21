#!/usr/bin/env python3
"""Validate the Defaults catalog without rewriting it or contacting providers.

Runtime rules follow CrystalCode's SettingsMapper, EndpointOptionsReader,
ModelSettings, ProviderDefinition, and ProviderCatalog. Defaults also requires
strict JSON, known document fields, one provider per source file, and a current
build artifact. This is a static check, not a substitute for the runtime loader.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import sys
from pathlib import Path
from urllib.parse import SplitResult, urlsplit

ROOT = Path(__file__).resolve().parent
INT32_MIN = -(1 << 31)
INT32_MAX = (1 << 31) - 1
INT64_MAX = (1 << 63) - 1
TOKEN = re.compile(r"[a-z][a-z0-9_-]*")
PROVIDER_ID = re.compile(r"[a-z0-9_-]+")
BUILTIN_PROTOCOLS = {"deepseek", "openai", "responses", "anthropic", "gemini", "ollama"}
THINKING_SENTINELS = {"default", "off", "none"}
REMOVED_SAMPLING = {"temperature", "topp", "top_p", "topk", "top_k"}
FILE_HOSTS = {
    "anthropic": "api.anthropic.com",
    "gemini": "generativelanguage.googleapis.com",
    "responses": "api.openai.com",
}
FILE_EXPIRY_LIMITS = {"anthropic": 2160, "responses": 720}

PROVIDER_FIELDS = {
    **dict.fromkeys(("type", "integration", "protocol", "baseUri", "organization",
                     "project", "tokenLimit", "apiKeyEnvironment", "apiKey"), str),
    **dict.fromkeys(("replayReasoningContent", "requireAssistantContent", "requiresApiKey"), bool),
    **dict.fromkeys(("models", "resourceTrim", "options", "body", "httpHeaders"), dict),
    "nativeTools": list,
}
MODEL_FIELDS = {
    **dict.fromkeys(("contextWindow", "maxTokens"), int),
    **dict.fromkeys(("contextWindows", "thinkingEfforts", "serviceTiers", "speeds", "nativeTools"), list),
    **dict.fromkeys(("thinking", "thinkingCanDisable", "imageInput", "audioInput",
                     "videoInput", "fileInput", "textTools"), bool),
    **dict.fromkeys(("options", "body", "responses"), dict),
}
RESPONSES_FIELDS = dict.fromkeys(
    ("systemAsInstructions", "includeEncryptedReasoning", "omitMaxOutputTokens",
     "systemAsDeveloper", "sessionAffinity", "promptCacheKey", "turnAffinity",
     "clientRequestId", "omitSampling"), bool,
)
RESOURCE_TRIM_FIELDS = {"keepRecent": int, "slack": int, "maxBytes": int, "includeUserResources": bool}
JSON_TYPES = {str: "a string", bool: "a boolean", int: "an integer", dict: "an object", list: "an array"}


class ObjectPairs(list):
    """Keep repeated JSON keys until their paths can be reported."""


def member(location: str, key: str) -> str:
    return f"{location}[{json.dumps(key)}]"


def normalized(value: object) -> str:
    return value.strip().lower() if isinstance(value, str) else ""


def integer_in_range(value: object, minimum: int = 1, maximum: int = INT32_MAX) -> bool:
    return type(value) is int and minimum <= value <= maximum


def reject_constant(_: str) -> None:
    raise ValueError("Non-finite numeric literals are not valid JSON.")


class CatalogValidator:
    def __init__(self) -> None:
        self.errors: list[str] = []
        self.warnings: list[str] = []

    def error(self, location: str, message: str) -> None:
        self.errors.append(f"{location}: {message}")

    def warn(self, location: str, message: str) -> None:
        self.warnings.append(f"{location}: {message}")

    def decode_pairs(self, value: object, location: str) -> object:
        if isinstance(value, ObjectPairs):
            result = {}
            for key, child in value:
                path = member(location, key)
                if key in result:
                    self.error(path, "Duplicate JSON key.")
                    continue
                result[key] = self.decode_pairs(child, path)
            return result
        if isinstance(value, list):
            return [self.decode_pairs(child, f"{location}[{index}]") for index, child in enumerate(value)]
        return value

    def read(self, path: Path, location: str) -> dict | None:
        try:
            decoded = json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=ObjectPairs,
                                 parse_constant=reject_constant)
            value = self.decode_pairs(decoded, location)
        except json.JSONDecodeError as error:
            self.error(f"{location}:{error.lineno}:{error.colno}", error.msg)
            return None
        except (OSError, UnicodeError, ValueError, RecursionError):
            self.error(location, "Could not read the file as strict UTF-8 JSON.")
            return None
        if not isinstance(value, dict):
            self.error(location, "Expected an object keyed by provider id.")
            return None
        return value

    def fields(self, document: dict, schema: dict, location: str) -> dict:
        names = {key.lower(): key for key in schema}
        result = {}
        seen = set()
        for key, value in document.items():
            path = member(location, key)
            name = names.get(key.lower())
            if name is None:
                message = "Unknown field. Use body for request parameters." if key.lower() in REMOVED_SAMPLING else "Unknown field."
                self.error(path, message)
            elif name in seen:
                self.error(path, "Duplicate field (field names are case-insensitive).")
            else:
                seen.add(name)
                expected = schema[name]
                if value is not None and type(value) is not expected:
                    self.error(path, f"Expected {JSON_TYPES[expected]}.")
                else:
                    result[name] = value
        return result

    def provider(self, entry: object, location: str) -> None:
        variants = entry if isinstance(entry, list) else [entry]
        if not variants:
            self.error(location, "Expected at least one protocol variant.")
        protocols = set()
        model_ids = set()
        for index, variant in enumerate(variants):
            path = f"{location}[{index}]" if isinstance(entry, list) else location
            if not isinstance(variant, dict):
                self.error(path, "Expected a provider object.")
                continue
            fields = self.fields(variant, PROVIDER_FIELDS, path)
            protocol = normalized(fields.get("protocol"))
            if len(protocol) > 64 or not TOKEN.fullmatch(protocol):
                self.error(f"{path}.protocol", "Expected a built-in protocol or a valid plugin protocol token.")
            elif protocol in protocols:
                self.error(f"{path}.protocol", "Protocol is configured more than once for this provider.")
            elif protocol not in BUILTIN_PROTOCOLS:
                self.warn(f"{path}.protocol", "Plugin protocol; runtime support depends on an installed plugin.")
            protocols.add(protocol)

            uri = self.base_uri(fields.get("baseUri"), f"{path}.baseUri")
            kind = normalized(fields.get("type"))
            integration = normalized(fields.get("integration"))
            models = fields.get("models") or {}
            if kind == "authentication":
                if not integration:
                    self.error(f"{path}.integration", "Authentication providers require an integration.")
                if not models:
                    self.error(f"{path}.models", "Authentication providers must list their own models.")
            elif kind not in {"", "default", "key"}:
                self.error(f"{path}.type", "Expected default, key, or authentication.")
            elif integration:
                self.error(f"{path}.integration", "Only authentication providers can name an integration.")
            elif not models:
                self.warn(f"{path}.models", "This endpoint lists no selectable models of its own.")

            if normalized(fields.get("tokenLimit")) not in {"", "max_tokens", "max_completion_tokens"}:
                self.error(f"{path}.tokenLimit", "Expected max_tokens or max_completion_tokens.")
            key = fields.get("apiKey")
            if key and key.strip() and not re.fullmatch(r"\{(?:env|file):[^{}]*[^{}\s][^{}]*\}", key.strip()):
                self.error(f"{path}.apiKey", "Do not store a literal API key; use apiKeyEnvironment.")

            options = self.endpoint_options(fields.get("options") or {}, protocol, f"{path}.options")
            if options.get("filesapi") is True and (kind == "authentication"
                    or fields.get("requiresApiKey") is False or not self.official_files_uri(uri, protocol)):
                self.error(f"{path}.options.filesApi", "Files API requires an official endpoint and API key authentication.")
            expiry = options.get("fileexpiryhours")
            if expiry is not None and (options.get("filesapi") is not True
                    or options.get("filereuse") is False
                    or not integer_in_range(expiry, maximum=FILE_EXPIRY_LIMITS[protocol])):
                self.error(f"{path}.options.fileExpiryHours", "Expected reusable Files API uploads and an expiry within the protocol limit.")
            self.check_headers(fields.get("httpHeaders") or {}, f"{path}.httpHeaders")
            self.check_native_tools(fields.get("nativeTools"), f"{path}.nativeTools")
            self.check_resource_trim(fields.get("resourceTrim") or {}, f"{path}.resourceTrim")
            for model_id, model in models.items():
                model_path = member(f"{path}.models", model_id)
                if not model_id.strip():
                    self.error(model_path, "Model id cannot be blank.")
                if model_id in model_ids:
                    self.error(model_path, "Model id is configured more than once for this provider.")
                model_ids.add(model_id)
                self.model(model, protocol, model_path)

    def base_uri(self, value: str | None, location: str) -> SplitResult | None:
        if value:
            value = value.strip()
            try:
                uri = urlsplit(value)
                port = uri.port
                if (uri.scheme in {"http", "https"} and uri.hostname and uri.username is None
                        and not re.search(r"[\x00-\x20\x7f\\]|\s", value) and port != 0):
                    return uri
            except ValueError:
                pass
        self.error(location, "Expected an absolute HTTP(S) URI without credentials.")
        return None

    @staticmethod
    def official_files_uri(uri: SplitResult | None, protocol: str) -> bool:
        paths = {"/v1", "/v1/"}
        if protocol == "gemini":
            paths.update({"/v1beta", "/v1beta/"})
        return bool(uri and uri.scheme == "https" and uri.hostname == FILE_HOSTS.get(protocol)
                    and uri.port in {None, 443} and not uri.query and not uri.fragment and uri.path in paths)

    def endpoint_options(self, options: dict, protocol: str, location: str) -> dict:
        result = {}
        seen = set()
        for key, value in options.items():
            path = member(location, key)
            name = key.lower()
            if name in seen:
                self.error(path, "Duplicate endpoint option (option names are case-insensitive).")
                continue
            seen.add(name)
            if name == "thinkingdisplay" and protocol == "anthropic":
                valid = normalized(value) in {"summarized", "omitted"}
                expected = "summarized or omitted"
            elif name == "fileexpiryhours" and protocol in FILE_EXPIRY_LIMITS:
                valid = integer_in_range(value, INT32_MIN)
                expected = "an integer"
            elif name == "fileuploadstrategy":
                valid = value in ("auto", "always", "largeOnly")
                expected = "auto, always, or largeOnly"
            elif name == "fileuploadthreshold":
                valid = integer_in_range(value)
                expected = "a positive 32-bit byte count"
            elif name in {"filesapi", "tokencounting", "filereuse"} and protocol in FILE_HOSTS:
                valid = type(value) is bool
                expected = "a boolean"
            else:
                self.error(path, "Unknown endpoint option or option not supported by this protocol.")
                continue
            if valid:
                result[name] = value
            else:
                self.error(path, f"Expected {expected}.")
        return result

    def check_headers(self, headers: dict, location: str) -> None:
        seen = set()
        for key, value in headers.items():
            path = member(location, key)
            name = key.lower()
            if name in seen:
                self.error(path, "Duplicate header name (header names are case-insensitive).")
            seen.add(name)
            if not re.fullmatch(r"[A-Za-z0-9!#$%&'*+.^_`|~-]+", key):
                self.error(path, "Invalid header name.")
            elif name in {"proxy-authorization", "transfer-encoding", "connection"}:
                self.error(path, "Reserved header name.")
            if value is not None and (not isinstance(value, str) or re.search(r"[\x00-\x08\x0a-\x1f\x7f]", value)):
                self.error(path, "Expected a string without invalid control characters, or null.")

    def check_resource_trim(self, document: dict, location: str) -> None:
        fields = self.fields(document, RESOURCE_TRIM_FIELDS, location)
        for key, minimum, maximum in (("keepRecent", 1, INT32_MAX), ("slack", 0, INT32_MAX),
                                      ("maxBytes", 0, INT64_MAX)):
            value = fields.get(key)
            if value is not None and not integer_in_range(value, minimum, maximum):
                self.error(f"{location}.{key}", f"Expected an integer from {minimum} to {maximum}.")

    def check_native_tools(self, tools: list | None, location: str) -> None:
        for index, tool in enumerate(tools or []):
            if not isinstance(tool, dict):
                self.error(f"{location}[{index}]", "Expected a native tool object.")

    def model(self, model: object, protocol: str, location: str) -> None:
        if not isinstance(model, dict):
            self.error(location, "Expected a model object.")
            return
        fields = self.fields(model, MODEL_FIELDS, location)
        context = fields.get("contextWindow")
        if not integer_in_range(context):
            self.error(f"{location}.contextWindow", "Required; expected a positive 32-bit integer.")
        max_tokens = fields.get("maxTokens")
        if max_tokens is not None and not integer_in_range(max_tokens):
            self.error(f"{location}.maxTokens", "Expected a positive 32-bit integer.")
        seen = set()
        for index, window in enumerate(fields.get("contextWindows") or []):
            path = f"{location}.contextWindows[{index}]"
            if not integer_in_range(window):
                self.error(path, "Expected a positive 32-bit integer.")
                continue
            if integer_in_range(context) and window > context:
                self.error(path, "Cannot exceed contextWindow.")
            if window in seen:
                self.error(path, "Duplicate context window.")
            seen.add(window)

        if fields.get("thinkingEfforts") and fields.get("thinking") is not True:
            self.error(f"{location}.thinkingEfforts", "Requires thinking to be enabled.")
        for key in ("thinkingEfforts", "serviceTiers", "speeds"):
            self.check_tokens(fields.get(key) or [], key, f"{location}.{key}")
        if fields.get("textTools") is True and protocol != "responses":
            self.error(f"{location}.textTools", "Only the responses protocol supports text tools.")
        responses = fields.get("responses")
        if responses is not None:
            path = f"{location}.responses"
            if protocol != "responses":
                self.error(path, "Only the responses protocol supports request switches.")
            switches = self.fields(responses, RESPONSES_FIELDS, path)
            if switches.get("omitSampling") is not None:
                self.error(f"{path}.omitSampling", "Removed; use omitMaxOutputTokens to omit the output token cap.")
        for key in fields.get("options") or {}:
            if key.lower() in REMOVED_SAMPLING:
                self.error(member(f"{location}.options", key), "Removed option; use body for request parameters.")
        self.check_native_tools(fields.get("nativeTools"), f"{location}.nativeTools")

    def check_tokens(self, values: list, field: str, location: str) -> None:
        seen = set()
        for index, value in enumerate(values):
            path = f"{location}[{index}]"
            token = normalized(value)
            if field == "thinkingEfforts" and token in THINKING_SENTINELS:
                continue  # The runtime ignores host sentinels in model effort lists.
            if not TOKEN.fullmatch(token) or (field != "thinkingEfforts" and token == "unset"):
                self.error(path, "Expected a valid token for this field.")
                continue
            if token in seen:
                self.error(path, "Duplicate token after normalization.")
            seen.add(token)

    def validate_source(self, catalog: dict, location: str, owners: dict) -> None:
        stem = Path(location).stem
        if not isinstance(catalog, dict) or set(catalog) != {stem}:
            self.error(location, f"Expected exactly one provider id matching the file stem: {json.dumps(stem)}.")
        if not isinstance(catalog, dict):
            return
        for name, provider in catalog.items():
            provider_path = member(location, name)
            provider_id = normalized(name)
            if not PROVIDER_ID.fullmatch(provider_id):
                self.error(provider_path, "Provider id must use letters, digits, hyphens, or underscores.")
            if provider_id in owners:
                self.error(provider_path, f"Provider id is already defined at {owners[provider_id]}.")
            else:
                owners[provider_id] = provider_path
            self.provider(provider, provider_path)

    def validate(self, root: Path) -> int:
        paths = sorted((root / "providers").glob("*.json"))
        if not paths:
            self.error("providers/", "No provider source files found.")
        sources = {}
        owners = {}
        complete_sources = bool(paths)
        for path in paths:
            location = f"providers/{path.name}"
            catalog = self.read(path, location)
            if catalog is None:
                complete_sources = False
                continue
            self.validate_source(catalog, location, owners)
            sources.update(catalog)

        generated = self.read(root / "providers.json", "providers.json")
        if generated is not None and complete_sources:
            for name in sorted(sources.keys() | generated.keys()):
                location = member("providers.json", name)
                if name not in sources:
                    self.error(location, "No matching provider source. Run python3 build_providers.py.")
                elif name not in generated:
                    self.error(location, "Missing provider from source. Run python3 build_providers.py.")
                elif json.dumps(sources[name], sort_keys=True) != json.dumps(generated[name], sort_keys=True):
                    self.error(location, "Does not match the provider source. Run python3 build_providers.py.")
        return len(sources)

    def validate_stream(self) -> None:
        try:
            decoded = json.load(sys.stdin.buffer, object_pairs_hook=ObjectPairs, parse_constant=reject_constant)
            sources = self.decode_pairs(decoded, "stdin")
        except (ValueError, RecursionError):
            self.error("stdin", "Expected strict JSON from the provider file builder.")
            return
        if not isinstance(sources, dict) or not sources:
            self.error("stdin", "Expected a nonempty object keyed by source filename.")
            return
        owners = {}
        for location, catalog in sources.items():
            self.validate_source(catalog, location, owners)


def diagnostic(level: str, message: str, color: int) -> None:
    prefix = f"{level}:"
    if sys.stderr.isatty() and "NO_COLOR" not in os.environ and os.environ.get("TERM") != "dumb":
        prefix = f"\033[{color}m{prefix}\033[0m"
    print(f"{prefix} {message}", file=sys.stderr)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source-stream", action="store_true", help="Validate compiled source catalogs from stdin.")
    args = parser.parse_args()
    validator = CatalogValidator()
    if args.source_stream:
        validator.validate_stream()
    else:
        count = validator.validate(ROOT)
    for warning in validator.warnings:
        diagnostic("Warning", warning, 33)
    if validator.errors:
        for error in validator.errors:
            diagnostic("Error", error, 31)
        print(f"Validation failed: {len(validator.errors)} error(s).", file=sys.stderr)
        return 1
    if not args.source_stream:
        print(f"Validated providers.json and {count} provider source files.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
