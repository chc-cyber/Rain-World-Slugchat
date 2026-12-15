"""Small transport for OpenAI-compatible text chat completions."""

import asyncio
from http.client import HTTPException
from ipaddress import ip_address
import json
from math import isfinite
from time import monotonic
from urllib.error import HTTPError, URLError
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, ProxyHandler, Request, build_opener


MAX_RESPONSE_BYTES = 256 * 1024
COMPLETIONS_PATH = "/chat/completions"


class ModelAPIError(RuntimeError):
    """An error safe to display without printing addresses, credentials or payloads."""

    def __init__(self, code, message):
        self.code = code
        super().__init__(message)


class NoRedirects(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def _completion_url(base_url):
    try:
        raw = base_url.strip()
        parsed = urlsplit(raw)
        host = parsed.hostname
        port = parsed.port
        if (not host or parsed.scheme not in ("https", "http") or parsed.username is not None
                or parsed.query or parsed.fragment or port == 0 or "\\" in raw
                or any(char.isspace() or not char.isprintable() for char in raw)):
            raise ValueError
        if parsed.scheme == "http" and not ip_address(host).is_loopback:
            raise ValueError
    except (AttributeError, TypeError, ValueError):
        raise ModelAPIError("invalid_config", "Use an HTTPS API URL or a literal loopback HTTP URL.") from None

    path = parsed.path.rstrip("/")
    if not path.endswith(COMPLETIONS_PATH):
        path += COMPLETIONS_PATH
    return parsed._replace(path=path).geturl(), host, parsed.scheme == "http"


class ModelAPI:
    def __init__(self, base_url: str, model: str, api_key: str, *, timeout: float = 15.0,
                 reasoning_effort: str | None = None):
        self._url, host, local_http = _completion_url(base_url)
        if not isinstance(model, str) or not model.strip():
            raise ModelAPIError("invalid_config", "Set the name of the model to call.")
        if (not isinstance(api_key, str) or not api_key.strip() and not local_http
                or any(not 33 <= ord(char) <= 126 for char in api_key.strip())):
            raise ModelAPIError("invalid_config", "Set a valid API key.")
        if type(timeout) not in (int, float) or not isfinite(timeout) or timeout <= 0:
            raise ModelAPIError("invalid_config", "Set a positive model request timeout.")
        if reasoning_effort not in (None, "none", "low", "high", "max"):
            raise ModelAPIError("invalid_config", "Choose a supported reasoning effort.")
        self._model = model.strip()
        self._api_key = api_key.strip()
        self._timeout = timeout
        self._reasoning_effort = reasoning_effort
        self._limit_field = "max_completion_tokens" if host == "api.openai.com" else "max_tokens"
        handlers = [NoRedirects()]
        if local_http:
            handlers.append(ProxyHandler({}))
        self._opener = build_opener(*handlers)

    async def complete(self, messages: list[dict], *, max_tokens: int = 160) -> str:
        if not isinstance(messages, list) or not messages or type(max_tokens) is not int or max_tokens <= 0:
            raise ModelAPIError("invalid_request", "Provide messages and a positive output token limit.")
        request_body = {"model": self._model, "messages": messages, "stream": False, self._limit_field: max_tokens}
        if self._reasoning_effort is not None:
            request_body["reasoning_effort"] = self._reasoning_effort
        try:
            payload = json.dumps(request_body, ensure_ascii=False, allow_nan=False).encode("utf-8")
        except (TypeError, ValueError, RecursionError):
            raise ModelAPIError("invalid_request", "The model messages could not be encoded.") from None

        headers = {"Content-Type": "application/json", "Accept": "application/json"}
        if self._api_key:
            headers["Authorization"] = f"Bearer {self._api_key}"
        request = Request(self._url, data=payload, headers=headers, method="POST")
        deadline = monotonic() + self._timeout
        try:
            return await asyncio.wait_for(asyncio.to_thread(self._fetch, request, deadline), self._timeout)
        except TimeoutError:
            raise ModelAPIError("timeout", "The model request timed out.") from None

    def _fetch(self, request, deadline):
        remaining = deadline - monotonic()
        if remaining <= 0:
            raise TimeoutError
        data = bytearray()
        try:
            with self._opener.open(request, timeout=remaining) as response:
                while len(data) <= MAX_RESPONSE_BYTES:
                    if monotonic() >= deadline:
                        raise TimeoutError
                    chunk = response.read1(min(65536, MAX_RESPONSE_BYTES + 1 - len(data)))
                    if not chunk:
                        break
                    data.extend(chunk)
        except HTTPError as exc:
            exc.close()
            raise ModelAPIError(f"http_{exc.code}", f"The model API returned HTTP {exc.code}.") from None
        except TimeoutError:
            raise
        except URLError as exc:
            if isinstance(exc.reason, TimeoutError):
                raise TimeoutError from None
            raise ModelAPIError("network_error", "The model API could not be reached.") from None
        except (HTTPException, OSError, ValueError):
            raise ModelAPIError("network_error", "The model API could not be reached.") from None

        if len(data) > MAX_RESPONSE_BYTES:
            raise ModelAPIError("invalid_response", "The model API response exceeded the size limit.")
        try:
            choice = json.loads(data)["choices"][0]
            content = choice["message"]["content"]
            finish = choice.get("finish_reason")
        except (KeyError, IndexError, TypeError, ValueError, RecursionError):
            raise ModelAPIError("invalid_response", "The model API did not return a text completion.") from None
        if not isinstance(content, str) or not content.strip() or finish not in (None, "stop"):
            raise ModelAPIError("invalid_response", "The model API did not return a complete text reply.")
        return content
