"""Public registry discovery and commit-pinned source preparation. Never run repository scripts."""
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import tempfile
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode, urlsplit
from urllib.request import build_opener, ProxyHandler, Request
import zipfile

import bootstrap
from downloads import directory, matches, SecureRedirect

CORE = "ComfyUI"
CORE_COMMIT = "98cc0bf84b7cb1383654c5b402e7612d875d6d22"
SHA = re.compile("[0-9a-f]{40}")
DIGEST = re.compile("[0-9a-f]{64}")
TAG = re.compile(r"v?\d+\.\d+\.\d+")


def require(valid, message):
    if not valid:
        raise ValueError(message)


def repository(raw):
    value = (raw or "").strip().removesuffix("/").removesuffix(".git")
    value = value.removeprefix("https://github.com/").removeprefix("github.com/")
    require(re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9-]{0,38}/[a-zA-Z0-9_.-]{1,100}", value)
            and value.split("/")[1] not in (".", "..") and not value.endswith("."),
            "请输入公开的 GitHub 仓库地址，例如 https://github.com/city96/ComfyUI-GGUF")
    return value


def component(name):
    require(isinstance(name, str) and 0 < len(name) <= 112 and not name.startswith(".")
            and not name.lower().endswith((".", " ", ".disabled"))
            and not re.search(r'[\\/:*?"<>|\x00-\x1f]', name) and not os.path.isreserved(name)
            and name.casefold() not in ("__pycache__", "comfyui", "__init__.py"),
            "插件名称无效，不能包含路径或保留名称")
    return name


def pin(name):
    repo, commit, digest = bootstrap.ARCHIVES[name]
    return dict(repo=repo, commit=CORE_COMMIT if name == CORE else commit,
                label="v" + bootstrap.CORE if name == CORE else commit[:10], digest=digest, kind="随附版本")


def defaults(group, rev):
    sources = dict(rev.get("sources", {}))
    sources.setdefault(CORE, group.get("corePin") or pin(CORE))
    for name in set(group["plan"]["plugins"] + rev["plan"]["plugins"]):
        if name not in sources:
            sources[name] = pin(name) if name in bootstrap.PLUGINS else local_pin("")
    return sources


def local_pin(digest, suggestion=""):
    return dict(repo=suggestion, commit="", label="本地副本", digest=digest, kind="手动导入")


def get_json(url):
    host = urlsplit(url).hostname
    require(host in ("api.github.com", "api.comfy.org", "pypi.org"), "未知的版本目录")
    client = build_opener(ProxyHandler(bootstrap.session.proxy), SecureRedirect())
    try:
        with client.open(Request(url, headers={"User-Agent": "ComfyUI-Hub/0.7",
                                               "Accept": "application/json"}), timeout=20) as response:
            body = response.read(8 * 1024**2 + 1)
        require(len(body) <= 8 * 1024**2, "版本列表过大")
        return json.loads(body)
    except HTTPError as ex:
        ex.close()
        reason = "访问受限，请稍后再试" if ex.code in (403, 429) else "请核对仓库和版本"
        raise ValueError(f"{host} 返回 HTTP {ex.code}，{reason}") from ex
    except (URLError, TimeoutError, ConnectionError, json.JSONDecodeError, UnicodeError) as ex:
        raise ValueError(f"{host} 暂时不可用，请检查网络或下载代理。") from ex


def search(query):
    query = (query or "").strip()
    require(1 <= len(query) <= 90, "请输入 1 到 90 个字符的插件名称")
    data = get_json("https://api.comfy.org/nodes/search?" + urlencode(dict(search=query, limit=50)))
    results = []
    seen = set()
    for entry in data.get("nodes", []):
        try:
            repo = repository(entry.get("repository"))
            name = component(repo.split("/")[1])
        except (ValueError, AttributeError):
            continue
        if repo.lower() in seen or entry.get("status") in ("NodeStatusBanned", "NodeStatusDeleted"):
            continue
        seen.add(repo.lower())
        results.append(dict(name=name, repo=repo, label=str(entry.get("name") or name)[:110],
                            registry=str(entry.get("id", ""))[:110], downloads=int(entry.get("downloads") or 0)))
    results.sort(key=lambda i: (query.casefold() not in (i["name"].casefold(), i["registry"].casefold()),
                                query.casefold() not in i["name"].casefold(), -i["downloads"]))
    return dict(matches=results)


def options(store, name, repo):
    repo = repository(repo)
    core = name == CORE
    require(not core or repo == bootstrap.ARCHIVES[CORE][0], "本体只能使用官方仓库")
    if not core:
        component(name)
    root = directory(store / "sources")
    cache = root / (hashlib.sha256(repo.encode()).hexdigest() + ".json")
    error = ""
    url = "https://api.github.com/repos/" + repo
    items = []
    try:
        if core:
            for r in get_json(url + "/releases?per_page=25"):
                tag = r.get("tag_name", "")
                if TAG.fullmatch(tag) and not r.get("draft") and not r.get("prerelease"):
                    items.append(dict(label=tag, commit="", date=(r.get("published_at") or "")[:10],
                                      description="正式版"))
        else:
            for r in get_json(url + "/commits?per_page=20"):
                sha = r.get("sha", "")
                if SHA.fullmatch(sha):
                    detail = r.get("commit") or {}
                    items.append(dict(label=sha[:10], commit=sha,
                                      date=((detail.get("committer") or {}).get("date") or "")[:10],
                                      description=" ".join((detail.get("message") or "").split())[:105]))
            try:
                tags = get_json(url + "/tags?per_page=15")
                items += [dict(label=str(t["name"])[:70], commit=t["commit"]["sha"], date="", description="标签")
                          for t in tags if SHA.fullmatch(t.get("commit", {}).get("sha", ""))]
            except ValueError as exc:
                error = f"只获取到提交记录。{exc}"
        require(items, "该仓库没有可用版本")
        with tempfile.NamedTemporaryFile(dir=root, delete=False, mode="w", encoding="utf8") as tmp:
            json.dump(items, tmp)
        Path(tmp.name).replace(cache)
    except ValueError as exc:
        if cache.is_file() and cache.resolve() == cache and cache.stat().st_size < 200_000:
            items = json.loads(cache.read_text(encoding="utf8"))
            error = f"{exc} 当前显示上次获取的列表。"
        elif name in bootstrap.ARCHIVES and repo == pin(name)["repo"]:
            error = f"{exc} 当前只显示随附版本。"
        else:
            raise
    if name in bootstrap.ARCHIVES and repo == pin(name)["repo"]:
        included = pin(name)
        found = next((i for i in items if i["commit"] == included["commit"]
                      or (core and i["label"] == included["label"])), None)
        if found:
            found.update(description="随附版本", commit=included["commit"])
        else:
            items.append(dict(label=included["label"], commit=included["commit"], date="", description="随附版本"))
    return dict(options=items, warning=error)


def github_source(store, name, repo, ref):
    repo = repository(repo)
    core = name == CORE
    if core:
        require(repo == bootstrap.ARCHIVES[CORE][0] and TAG.fullmatch(ref), "本体仅接受官方正式版本号")
        if ref == "v" + bootstrap.CORE:
            return pin(name), bootstrap.archive(store, name)
        sha = get_json(f"https://api.github.com/repos/{repo}/commits/{ref}").get("sha", "")
    else:
        component(name)
        sha = ref
    require(SHA.fullmatch(sha), "请先选择一个完整的 GitHub 提交")
    if name in bootstrap.PLUGINS and repo == pin(name)["repo"] and sha == pin(name)["commit"]:
        return pin(name), bootstrap.archive(store, name)
    root = directory(store / "sources")
    key = hashlib.sha256((repo + "/" + sha).encode()).hexdigest()
    from transactions import source_lock
    with source_lock(store, key, bootstrap.session.checkpoint):
        return download_source(root, key, name, repo, sha, ref, core)


def download_source(root, key, name, repo, sha, ref, core):
    pointer = root / (key + ".ref")
    if pointer.exists() and pointer.resolve() == pointer and pointer.stat().st_size == 64:
        digest = pointer.read_text(encoding="ascii")
        if DIGEST.fullmatch(digest) and matches(root / (digest + ".zip"), digest):
            return dict(repo=repo, commit=sha, label=ref if core else sha[:10], digest=digest,
                        kind="GitHub"), root / (digest + ".zip")
    url = f"https://codeload.github.com/{repo}/zip/{sha}"
    part = root / (key + ".part")
    require(part.resolve() == part and (not part.exists() or part.stat().st_nlink == 1), "源码缓存不能使用链接")
    opener = build_opener(ProxyHandler(bootstrap.session.proxy), SecureRedirect())
    for attempt in range(3):
        bootstrap.session.checkpoint()
        try:
            bootstrap.session.transfer(name, "GitHub", url, part, 0, opener)
            break
        except HTTPError as exc:
            exc.close()
            if exc.code == 416:
                part.unlink(missing_ok=True)
            if attempt == 2 or (exc.code < 500 and exc.code not in (408, 416, 429)):
                raise ValueError(f"GitHub 下载失败，HTTP {exc.code}。请核对代理或仓库。") from exc
        except (URLError, TimeoutError, ConnectionError, http.client.HTTPException) as exc:
            if attempt == 2:
                raise ValueError("GitHub 归档连接中断，进度已保留。请检查网络或下载代理后重试。") from exc
        bootstrap.session.status("重试", name, "GitHub")
    try:
        with zipfile.ZipFile(part) as data:
            require(data.comment == sha.encode(), "下载归档的提交号与所选版本不一致")
        with part.open("rb") as file:
            digest = hashlib.file_digest(file, "sha256").hexdigest()
        archive = root / (digest + ".zip")
        part.replace(archive)
        with tempfile.NamedTemporaryFile(dir=root, delete=False, mode="w", encoding="ascii") as tmp:
            tmp.write(digest)
        Path(tmp.name).replace(pointer)
        return dict(repo=repo, commit=sha, label=ref if core else sha[:10], digest=digest, kind="GitHub"), archive
    except (zipfile.BadZipFile, ValueError):
        part.unlink(missing_ok=True)
        raise


def saved_archive(store, name, source):
    if name in bootstrap.ARCHIVES and source == pin(name):
        return bootstrap.archive(store, name)
    digest = source["digest"]
    require(DIGEST.fullmatch(digest), "归档标识损坏")
    file = directory(store / "sources") / (digest + ".zip")
    if not matches(file, digest):
        if source["kind"] != "GitHub":
            raise ValueError("本地副本已缺失或发生变化，请重新预览。")
        repo, sha = repository(source["repo"]), source["commit"]
        require(SHA.fullmatch(sha), "提交编号不完整")
        bootstrap.session.fetch(name, f"https://codeload.github.com/{repo}/zip/{sha}", digest, file)
    return file
