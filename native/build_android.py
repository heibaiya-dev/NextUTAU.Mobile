"""使用 Android NDK 直接编译 Worldline 与 GAME，不需要 Bazel 或桌面编译器。"""

import argparse
import ast
import base64
from concurrent.futures import ThreadPoolExecutor
import hashlib
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
from urllib.request import urlopen
import zipfile


NATIVE = Path(__file__).resolve().parent
CPP = NATIVE / 'upstream_cpp'
LOCAL = NATIVE.parent / '.local'
CACHE = LOCAL / 'native-tools' / 'downloads'
OUT = NATIVE.parent / 'artifacts' / 'native'
NDK_VERSION = (NATIVE / 'android-ndk-version.txt').read_text().strip()
TARGETS = {'android-arm64': 'aarch64-linux-android24', 'android-x64': 'x86_64-linux-android24'}
DEPS = {'xxhash', 'libgvps', 'libnpy', 'libpyin', 'world', 'miniaudio', 'game_cpp', 'ggml', 'pocketfft'}


def packages():
    # 只读 MODULE.bazel 已固定的下载参数字面量，不执行 Starlark。
    for module in ('worldline', 'game'):
        tree = ast.parse((NATIVE / module / 'MODULE.bazel').read_text(encoding='utf-8'))
        for node in tree.body:
            if not isinstance(node, ast.Expr) or not isinstance(node.value, ast.Call):
                continue
            if getattr(node.value.func, 'id', '') not in ('http_archive', 'frozen_archive'):
                continue
            pkg = {kw.arg: ast.literal_eval(kw.value) for kw in node.value.keywords}
            if pkg['name'] in DEPS:
                yield pkg


def fetch(pkg, work):
    name = pkg['name']
    digest = pkg.get('sha256') or base64.b64decode(pkg['integrity'].removeprefix('sha256-')).hex()
    archive = CACHE / digest
    if not archive.exists() or hashlib.sha256(archive.read_bytes()).hexdigest() != digest:
        # 使用 GitHub 归档的最终下载地址，避免额外重定向。
        url = re.sub(r'^https://github.com/(.*?)/archive/(.*)\.(zip|tar.gz)$',
                     r'https://codeload.github.com/\1/\3/\2', pkg['urls'][0])
        print(f'{name}: {url}', flush=True)
        temp = work / f'{name}.archive'
        with urlopen(url, timeout=60) as response, temp.open('wb') as out:
            shutil.copyfileobj(response, out)
        if hashlib.sha256(temp.read_bytes()).hexdigest() != digest:
            raise ValueError(f'{name}: SHA-256 不匹配')
        temp.replace(archive)

    if zipfile.is_zipfile(archive):
        with zipfile.ZipFile(archive) as source:
            source.extractall(work)
    else:
        with tarfile.open(archive, 'r:gz') as source:
            source.extractall(work, filter='data')
    dest = work / name
    (work / pkg['strip_prefix']).rename(dest)
    for patch in pkg.get('patches', []):
        path = CPP / 'third_party' / patch.split(':')[-1]
        # 只对临时解包目录应用上游补丁，不让 git 按外层仓库路径过滤补丁。
        subprocess.run(['git', 'apply', '--whitespace=nowarn', path], cwd=dest, check=True,
                       env={**os.environ, 'GIT_CEILING_DIRECTORIES': str(work)})


def write_notices(work, toolchain):
    # 直接收录所用归档的声明，包括没有独立许可证文件的源码头注释。
    def text(path):
        return path.read_text(encoding='utf-8').strip()

    def header(path):
        return text(work / path).split('*/', 1)[0].removeprefix('/*').strip()

    def line_comments(path):
        lines = text(work / path).split('\n\n', 1)[0].splitlines()
        return '\n'.join(line.removeprefix('//').removeprefix(' ') for line in lines)

    revision = text(NATIVE / 'worldline/upstream-revision.txt')
    sources = '\n'.join(f"{p['name']}: {p['urls'][0]}" for p in packages())
    sections = [
        ('NextUTAU Mobile — Android native libraries', sources),
        ('OpenUtau Mobile — GAME C ABI (Apache-2.0)', text(NATIVE.parent / 'LICENSE')),
        (f'OpenUtau Worldline ({revision})', text(NATIVE / 'worldline/LICENSE.worldline.txt')),
        ('WORLD — Copyright 2012, 2017 Masanori Morise; FFT by Takuya Ooura',
         text(work / 'world/LICENSE.txt')),
        ('WORLD macrodefinitions.h', line_comments('world/src/world/macrodefinitions.h')),
        ('libgvps', text(work / 'libgvps/LICENSE')),
        ('libpyin', header('libpyin/pyin.c')),
        ('libpyin math functions', header('libpyin/math-funcs.c')),
        ('libnpy', header('libnpy/include/npy.hpp')),
        ('xxHash', text(work / 'xxhash/LICENSE')),
        ('miniaudio (MIT-0)', text(work / 'miniaudio/LICENSE')),
        ('KakaruHayate/game.cpp — MIT, same as openvpi/GAME', text(NATIVE / 'android/LICENSE.GAME.txt')),
        ('ggml — includes MIT-licensed code Copyright (c) 2023 Jeffrey Quesnelle and Bowen Peng',
         text(work / 'ggml/LICENSE')),
        ('llamafile', line_comments('ggml/src/ggml-cpu/llamafile/sgemm.cpp')),
        ('pocketfft', header('pocketfft/pocketfft_hdronly.h')),
        ('Android NDK — LLVM runtime notices', text(toolchain / 'NOTICE')),
    ]
    content = '\n\n'.join(f'=== {name} ===\n\n{notice}' for name, notice in sections) + '\n'
    OUT.mkdir(parents=True, exist_ok=True)
    (OUT / 'THIRD-PARTY-NOTICES.txt').write_text(content, encoding='utf-8', newline='\n')


def worldline(work):
    src = CPP / 'worldline'
    includes = [NATIVE / 'android', CPP, work, work / 'world/src', work / 'libnpy/include',
                work / 'libpyin', work / 'libgvps', work / 'xxhash', work / 'miniaudio']
    sources = [src / 'audio_output.cc', src / 'worldline.cpp', src / 'common/vec_utils.cpp',
               src / 'model/continuous_noise.cpp', src / 'model/effects.cpp', work / 'xxhash/xxhash.c']
    for folder, pattern in [(src / 'f0', '*.cpp'), (work / 'world/src', '*.cpp'),
                            (work / 'libpyin', '*.c'), (work / 'libgvps', '*.c')]:
        sources.extend(sorted(folder.glob(pattern)))
    for source in sources:
        yield source, ['-DFP_TYPE=double', *[f'-I{i}' for i in includes]]


def game(work, rid):
    # 对应 game.BUILD 和 ggml.BUILD 的 CPU 目标；不编译命令行、模型数据或测试。
    ggml = work / 'ggml/src'
    backend = work / 'game_cpp'
    includes = [f'-I{ggml.parent / "include"}', f'-I{ggml}', f'-I{ggml / "ggml-cpu"}']
    flags = ['-fno-associative-math', *includes, '-DGGML_SCHED_MAX_COPIES=4', '-D_GNU_SOURCE',
             '-D_XOPEN_SOURCE=600', '-DGGML_VERSION="0.19.0"', '-DGGML_COMMIT="unknown"']
    for file in ('ggml.c', 'ggml.cpp', 'ggml-alloc.c', 'ggml-backend.cpp', 'ggml-backend-meta.cpp',
                 'ggml-opt.cpp', 'ggml-threading.cpp', 'ggml-quants.c', 'gguf.cpp'):
        yield ggml / file, flags
    arch = 'arm' if rid == 'android-arm64' else 'x86'
    for file in ('ggml-cpu.c', 'ggml-cpu.cpp', 'repack.cpp', 'hbm.cpp', 'quants.c', 'traits.cpp',
                 'amx/amx.cpp', 'amx/mmq.cpp', 'binary-ops.cpp', 'unary-ops.cpp', 'vec.cpp', 'ops.cpp',
                 f'arch/{arch}/quants.c', f'arch/{arch}/repack.cpp', 'llamafile/sgemm.cpp'):
        yield ggml / 'ggml-cpu' / file, [*flags, '-DGGML_USE_CPU_REPACK', '-DGGML_USE_LLAMAFILE']
    for file in ('ggml-backend-dl.cpp', 'ggml-backend-reg.cpp'):
        yield ggml / file, [*flags, '-DGGML_USE_CPU']
    model_flags = ['-fno-associative-math', *includes, '-DGGML_USE_CPU', f'-I{work / "pocketfft"}',
                   f'-I{backend / "include"}', f'-I{backend / "src"}', '-DGAME_GGML_VERSION_MAJOR=0',
                   '-DGAME_GGML_VERSION_MINOR=1', '-DGAME_GGML_VERSION_PATCH=0']
    for stem in ('backend', 'gguf_io', 'tensor_utils', 'ops_basic', 'ops_ffn', 'ops_rope', 'ops_attn',
                 'ops_joint_attn', 'model_encoder', 'model_segmenter', 'model_estimator', 'model',
                 'mel', 'decode', 'rng', 'd3pm'):
        yield backend / 'src' / (stem + '.cpp'), model_flags
    yield NATIVE / 'game/game_bridge.cpp', model_flags


def build(toolchain, work, rid, library, sources, jobs):
    print(f'{rid}: {library}', flush=True)
    obj = work / rid / library
    obj.mkdir(parents=True)
    target = f'--target={TARGETS[rid]}'
    suffix = '.exe' if sys.platform == 'win32' else ''
    cxx = toolchain / 'bin' / ('clang++' + suffix)
    cc = toolchain / 'bin' / ('clang' + suffix)

    def compile_one(item):
        i, (src, options) = item
        output = obj / f'{i}.o'
        compiler = [cc, '-std=gnu11'] if src.suffix == '.c' else [cxx, '-std=c++17']
        subprocess.run([*compiler, target, '-O2', '-DNDEBUG', '-fPIC', '-fvisibility=hidden',
                        '-ffunction-sections', '-fdata-sections', f'-ffile-prefix-map={work}=.',
                        f'-ffile-prefix-map={NATIVE}=native', *options, '-c', src, '-o', output], check=True)
        return output

    with ThreadPoolExecutor(jobs) as pool:
        objects = list(pool.map(compile_one, enumerate(sources)))
    soname = f'lib{library}.so'
    subprocess.run([cxx, target, '-shared', '-static-libstdc++', '-Wl,-z,defs,-z,max-page-size=16384',
                    '-Wl,--exclude-libs,ALL,--gc-sections', '-Wl,-soname,' + soname, '-s',
                    *objects, '-pthread', '-ldl', '-lm', '-llog', '-o', obj / soname], check=True)
    (OUT / rid).mkdir(parents=True, exist_ok=True)
    (obj / soname).replace(OUT / rid / soname)
    print(OUT / rid / soname, flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    default_ndk = os.environ.get('ANDROID_NDK_HOME') or LOCAL / 'android/ndk' / NDK_VERSION
    parser.add_argument('--ndk', type=Path, default=default_ndk)
    parser.add_argument('--rid', choices=TARGETS, nargs='+', default=list(TARGETS))
    parser.add_argument('--jobs', type=int, default=min(4, os.cpu_count() or 1))
    args = parser.parse_args()
    host = {'win32': 'windows', 'darwin': 'darwin', 'linux': 'linux'}[sys.platform]
    toolchain = args.ndk.resolve() / 'toolchains/llvm/prebuilt' / (host + '-x86_64')
    CACHE.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=CACHE.parent) as temp:
        work = Path(temp)
        with ThreadPoolExecutor(args.jobs) as pool:
            list(pool.map(lambda pkg: fetch(pkg, work), packages()))
        write_notices(work, toolchain)
        for rid in args.rid:
            build(toolchain, work, rid, 'worldline', worldline(work), args.jobs)
            build(toolchain, work, rid, 'opum_game', game(work, rid), args.jobs)


if __name__ == '__main__':
    main()
