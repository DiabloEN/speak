import errno
import io
import json
import math
import os
import sys
import time
import wave
from contextlib import contextmanager
from pathlib import Path


RATE = 16_000
API_URL = "https://api.openai.com/v1/audio/transcriptions"
GIGAAM_REPO = "istupakov/gigaam-v4-onnx"
GIGAAM_REVISION = "fd46e027c4be9f94f56d2aa53443aacf7dad340d"
GIGAAM_WEIGHTS = "v4_ctc.int8.onnx"
GIGAAM_WEIGHT_BYTES = 247_197_219
GIGAAM_CONFIG = ("config.json", "v4_ctc_e2e_vocab.txt")


class Failure(Exception):
    def __init__(self, code, message, detail=None):
        super().__init__(f"{message}\n\nГОВОРИ! · {code}" + (f"\n{detail}" if detail else ""))


def error_detail(error):
    return f"{type(error).__name__}: {error}"


def audio_failure(error, decoding=False):
    if isinstance(error, FileNotFoundError):
        return Failure("AUDIO-MISSING", "Исходный файл не найден. Если его перенесли, уберите задание из очереди и добавьте файл заново.", error_detail(error))
    if isinstance(error, PermissionError):
        return Failure("AUDIO-ACCESS", "Windows не даёт прочитать файл. Проверьте доступ или скопируйте запись в локальную папку.", error_detail(error))
    message = ("Чтение звука прервалось. Проверьте, что файл скачан целиком и воспроизводится. При необходимости пересохраните его в WAV или MP3."
               if decoding else "Не удалось открыть аудио или видео. Проверьте, что запись воспроизводится. Если формат не поддерживается, пересохраните запись в WAV или MP3.")
    return Failure("AUDIO-DECODE" if decoding else "AUDIO-OPEN", message, error_detail(error))


def emit(kind, **data):
    print(json.dumps(dict(kind=kind, **data), ensure_ascii=True), flush=True)


def clock(seconds):
    minutes, seconds = divmod(round(seconds * 100), 6000)
    hours, minutes = divmod(minutes, 60)
    return f"{hours:02}:{minutes:02}:{seconds // 100:02}.{seconds % 100:02}"


def decoded_blocks(container, stream, seconds):
    import av
    import numpy as np

    fifo = av.AudioFifo()
    resampler = av.AudioResampler(format="s16", layout="mono", rate=RATE)
    target = RATE * seconds
    window = RATE // 5
    frames = iter(container.decode(stream))
    carry = np.empty(0, dtype=np.int16)

    while True:
        frame = next(frames, None)
        if frame is not None:
            frame.pts = None
        for resampled in resampler.resample(frame):
            resampled.pts = None
            fifo.write(resampled)
            while fifo.samples >= target - carry.size:
                audio = fifo.read(target - carry.size).to_ndarray().reshape(-1)
                if carry.size:
                    audio = np.concatenate((carry, audio))
                # Put the cut in the quietest 200 ms near the nominal boundary.
                tail = audio[-2 * RATE:]
                energy = np.abs(tail.astype(np.int32)).reshape(-1, window).mean(axis=1)
                cut = target - 2 * RATE + (int(energy.argmin()) + 1) * window
                carry = audio[cut:].copy()
                yield audio[:cut]
        if frame is None:
            break
    if fifo.samples:
        carry = np.concatenate((carry, fifo.read(fifo.samples).to_ndarray().reshape(-1)))
    if carry.size:
        yield carry


def audio_blocks(container, stream, seconds):
    import av

    try:
        yield from decoded_blocks(container, stream, seconds)
    except (av.FFmpegError, OSError) as error:
        raise audio_failure(error, decoding=True) from error


CUDA_DLLS = (
    "cublasLt64_12.dll", "cublas64_12.dll",
    "cudnn64_9.dll", "cudnn_graph64_9.dll", "cudnn_ops64_9.dll", "cudnn_cnn64_9.dll",
)


def nvidia_devices():
    import ctypes as ct

    system = Path(os.environ.get("SystemRoot", r"C:\Windows")) / "System32"
    driver = ct.WinDLL(str(system / "nvcuda.dll"))

    def check(result):
        if result:
            raise RuntimeError(f"CUDA driver error {result}.")

    check(driver.cuInit(0))
    version, count = ct.c_int(), ct.c_int()
    check(driver.cuDriverGetVersion(ct.byref(version)))
    check(driver.cuDeviceGetCount(ct.byref(count)))
    devices = []
    for index in range(count.value):
        handle, major, minor = ct.c_int(), ct.c_int(), ct.c_int()
        ram, label = ct.c_size_t(), ct.create_string_buffer(256)
        check(driver.cuDeviceGet(ct.byref(handle), index))
        check(driver.cuDeviceGetName(label, len(label), handle))
        check(driver.cuDeviceGetAttribute(ct.byref(major), 75, handle))
        check(driver.cuDeviceGetAttribute(ct.byref(minor), 76, handle))
        check(driver.cuDeviceTotalMem_v2(ct.byref(ram), handle))
        devices.append(dict(name=label.value.decode("utf-8", "replace"), index=index,
                            capability=(major.value, minor.value), mib=ram.value // (1024 * 1024)))
    return version.value, devices


def cuda_library_paths(home, data):
    roots = [Path(home) / "cuda-libs", Path(data) / "cuda-libs"]
    if os.getenv("GOVORI_CUDA_DIR"):
        roots.insert(0, Path(os.environ["GOVORI_CUDA_DIR"]))
    installed = Path(os.environ.get("ProgramFiles", r"C:\Program Files"))
    toolkit = installed / "NVIDIA GPU Computing Toolkit" / "CUDA"
    cudnn = installed / "NVIDIA" / "CUDNN"
    roots.extend(sorted(toolkit.glob("v12.*"), reverse=True))
    roots.extend(sorted(cudnn.glob("v9.*"), reverse=True))
    for name in ("CUDA_PATH", "CUDNN_PATH"):
        if os.getenv(name):
            roots.append(Path(os.environ[name]))

    directories = []
    for root in roots:
        if root.is_dir():
            directories.append(root)
            directories.extend(sorted(root.glob("**/bin/12*"), reverse=True))
            directories.extend(sorted(root.glob("**/bin/x64"), reverse=True))
            directories.extend(sorted(root.glob("**/bin"), reverse=True))
    directories.extend(Path(item.strip('"')) for item in os.environ.get("PATH", "").split(os.pathsep) if item)
    return {dll: next((item / dll for item in directories if item.is_absolute() and (item / dll).is_file()), None)
            for dll in CUDA_DLLS}


@contextmanager
def cuda_libraries(paths):
    import ctypes as ct

    handles = []
    folders = dict.fromkeys(str(item.parent) for item in paths.values())
    previous_path = os.environ.get("PATH", "")
    try:
        for folder in folders:
            handles.append(os.add_dll_directory(folder))
        os.environ["PATH"] = os.pathsep.join([*folders, previous_path])
        libraries = [ct.WinDLL(str(path)) for path in paths.values()]
        yield
    finally:
        os.environ["PATH"] = previous_path
        for handle in reversed(handles):
            handle.close()


def model_files_ready(path):
    return (all((path / item).is_file() for item in ("model.bin", "config.json", "tokenizer.json"))
            and any(path.glob("vocabulary.*")))


def model_location(home, data, name):
    from huggingface_hub import try_to_load_from_cache

    for cache in (Path(home) / "models", Path(data) / "models"):
        location = cache / name
        if model_files_ready(location):
            return str(location)
        found = try_to_load_from_cache(f"Systran/faster-whisper-{name}", "model.bin", cache_dir=str(cache))
        if isinstance(found, str) and model_files_ready(Path(found).parent):
            return str(Path(found).parent)
    return None


def download_weights(repo, filename, cache, revision=None, expected_bytes=None):
    from huggingface_hub import hf_hub_download
    from tqdm.std import tqdm

    reported = -1

    class WeightsProgress(tqdm):
        def __init__(self, *args, **kwargs):
            kwargs.update(disable=False, mininterval=0.25, file=io.StringIO())
            super().__init__(*args, **kwargs)

        def display(self, msg=None, pos=None):
            nonlocal reported
            # Xet can report its individual downloads alongside the full file.
            if expected_bytes is not None:
                if self.total != expected_bytes or self.n <= reported:
                    return
                reported = self.n
            emit("download", received=int(self.n), total=int(self.total or 0))

    return Path(hf_hub_download(repo, filename, revision=revision, cache_dir=cache,
                                token=False, tqdm_class=WeightsProgress))


def download_whisper(name, cache):
    from huggingface_hub import snapshot_download

    emit("stage", activity="download", model=name)
    repo = f"Systran/faster-whisper-{name}"
    try:
        weights = download_weights(repo, "model.bin", cache)
        location = Path(snapshot_download(
            repo, revision=weights.parent.name, cache_dir=cache, token=False,
            allow_patterns=["config.json", "tokenizer.json", "vocabulary.*", "preprocessor_config.json"],
        ))
    except Exception as error:
        cause = error
        while cause.__cause__ is not None and not isinstance(cause, OSError):
            cause = cause.__cause__
        if isinstance(cause, OSError) and (cause.errno == errno.ENOSPC or getattr(cause, "winerror", None) in (39, 112)):
            failure = Failure("WHISPER-DISK", "На диске закончилось место при скачивании Whisper. Освободите место на диске с папкой %LOCALAPPDATA% и повторите запуск.", error_detail(cause))
        elif isinstance(cause, PermissionError):
            failure = Failure("WHISPER-ACCESS", "Движок не может записать модель Whisper в кэш. Проверьте право записи в папку models в каталоге данных ГОВОРИ! и повторите запуск.", error_detail(cause))
        else:
            failure = Failure("WHISPER-DOWNLOAD", "Не удалось скачать Whisper с Hugging Face. Проверьте, открывается ли huggingface.co и есть ли место на диске с кэшем модели. Затем повторите запуск.", error_detail(error))
        raise failure from error

    if not model_files_ready(location):
        raise Failure("WHISPER-INCOMPLETE", "Whisper скачался не полностью. Нажмите «Распознать», чтобы докачать модель.", repo)
    return str(location)


def gpu_status(home, data, paths):
    try:
        driver, devices = nvidia_devices()
    except (OSError, RuntimeError) as error:
        return dict(state="driver", reason="Драйвер NVIDIA не запустился. Если у вас карта NVIDIA, установите или обновите её драйвер. Для другой видеокарты выберите OpenAI API.",
                    detail=error_detail(error))
    if not devices:
        return dict(state="no_device", reason="Драйвер не обнаружил CUDA-совместимую видеокарту NVIDIA. Проверьте «Видеоадаптеры» в диспетчере устройств или выберите OpenAI API.")
    device = max(devices, key=lambda d: (d["capability"] >= (7, 5), d["mib"], d["capability"]))
    info = dict(device, driver=driver)
    info["capability"] = ".".join(map(str, device["capability"]))
    info["model"] = "large-v3" if device["mib"] >= 7168 else "small"
    if driver < 12000:
        return dict(info, state="driver", reason="Драйвер NVIDIA не поддерживает CUDA 12. Обновите драйвер.")
    missing = [name for name, file in paths.items() if file is None]
    if missing:
        if device["capability"] < (7, 5):
            return dict(info, state="unsupported", reason="Официальный набор CUDA 12 и cuDNN 9 рассчитан на карты с Compute Capability 7.5 и выше.")
        return dict(info, state="missing", reason="Установите CUDA Toolkit 12 и cuDNN 9 для CUDA 12.",
                    detail="Missing DLLs: " + ", ".join(missing))
    try:
        with cuda_libraries(paths):
            import ctranslate2

            available = ctranslate2.get_supported_compute_types("cuda", device["index"])
            preferred = ("float16", "int8_float16", "int8_float32", "float32") if info["model"] == "large-v3" else (
                "int8_float16", "float16", "int8_float32", "float32")
            compute = next(kind for kind in preferred if kind in available)
        cached = model_location(home, data, info["model"]) is not None
        return dict(info, state="ready", compute=compute, cached=cached)
    except (ImportError, OSError, RuntimeError, StopIteration) as error:
        return dict(info, state="broken", reason="Движок GPU не смог загрузить библиотеки. Проверьте CUDA 12, cuDNN 9 для CUDA 12 и Microsoft Visual C++ Redistributable x64.",
                    detail=error_detail(error))


def gpu_failure(error, opening=False):
    detail = error_detail(error)
    message = detail.lower()
    if isinstance(error, MemoryError) or "out of memory" in message or "cublas_status_alloc_failed" in message:
        return Failure("GPU-VRAM", "Для Whisper не хватило видеопамяти. Закройте игры и другие программы, использующие GPU, и повторите запуск. Можно переключиться на OpenAI API.", detail)
    if isinstance(error, ImportError) or any(part in message for part in ("cuda", "cudnn", "cublas", ".dll")):
        return Failure("GPU-CUDA", "Сбой в движке NVIDIA. Откройте «Настроить GPU» и нажмите «Проверить снова». Если библиотеки уже найдены, проверьте их версии и обновите драйвер NVIDIA.", detail)
    if opening:
        return Failure("WHISPER-LOAD", "Движок не смог открыть модель Whisper. Проверьте доступ к сохранённым файлам модели. Если при загрузке был сбой, переместите папку этой модели, чтобы ГОВОРИ! скачало её заново.", detail)
    return Failure("GPU-TRANSCRIBE", "Whisper прервал распознавание на видеокарте. Повторите запуск. Если ошибка повторится, скопируйте диагностику или попробуйте OpenAI API.", detail)


@contextmanager
def gpu_engine(job):
    home, data = job["home"], job["data"]
    paths = cuda_library_paths(home, data)
    status = gpu_status(home, data, paths)
    if status["state"] != "ready":
        codes = dict(driver="GPU-DRIVER", no_device="GPU-NO-DEVICE", unsupported="GPU-UNSUPPORTED",
                     missing="GPU-LIBRARIES", broken="GPU-CUDA")
        raise Failure(codes[status["state"]], status["reason"], status.get("detail"))
    name = status["model"]
    model_source = model_location(home, data, name)
    if model_source is None:
        model_source = download_whisper(name, Path(data) / "models")
    emit("stage", activity="load", model=name)
    opening = True
    try:
        with cuda_libraries(paths):
            from faster_whisper import BatchedInferencePipeline, WhisperModel

            model = WhisperModel(model_source, device="cuda", device_index=status["index"],
                                 compute_type=status["compute"], local_files_only=True)
            pipeline = BatchedInferencePipeline(model=model)
            opening = False
            yield pipeline, 16 if status["mib"] >= 12288 else 4, name
    except (ImportError, OSError, RuntimeError, ValueError, MemoryError) as error:
        raise gpu_failure(error, opening) from error


def gpu_text(pipeline, audio, language, offset, batch_size):
    waveform = audio.astype("float32") / 32768.0
    segments, _ = pipeline.transcribe(
        waveform, language=language or None, task="transcribe", batch_size=batch_size,
        vad_filter=True, vad_parameters={"min_silence_duration_ms": 700, "speech_pad_ms": 200},
        condition_on_previous_text=False, beam_size=1, temperature=0.0,
        no_speech_threshold=0.6, log_prob_threshold=-1.0, compression_ratio_threshold=2.4,
    )
    return "\n".join(
        f"[{clock(s.start + offset)} – {clock(s.end + offset)}] {s.text.strip()}"
        for s in segments if s.text.strip()
    )


def gigaam_engine(job):
    try:
        from huggingface_hub import snapshot_download, try_to_load_from_cache
        from onnx_asr import load_model
        from onnxruntime import SessionOptions
    except (ImportError, OSError) as error:
        raise Failure("GIGAAM-RUNTIME", "Не загрузился движок GigaAM v4. Обновите ГОВОРИ! целиком и проверьте Microsoft Visual C++ Redistributable x64.", error_detail(error)) from error

    cache = Path(job["data"]) / "models"
    cached = try_to_load_from_cache(GIGAAM_REPO, GIGAAM_WEIGHTS, revision=GIGAAM_REVISION, cache_dir=cache)
    location = Path(cached).parent if isinstance(cached, str) else None
    if location is None or not all((location / file).is_file() for file in GIGAAM_CONFIG):
        emit("stage", activity="download", model="GigaAM v4")
        try:
            download_weights(GIGAAM_REPO, GIGAAM_WEIGHTS, cache, GIGAAM_REVISION, GIGAAM_WEIGHT_BYTES)
            location = Path(snapshot_download(
                GIGAAM_REPO, revision=GIGAAM_REVISION, cache_dir=cache, token=False,
                allow_patterns=list(GIGAAM_CONFIG),
            ))
        except Exception as error:
            raise Failure("GIGAAM-DOWNLOAD", "Не удалось скачать GigaAM v4. Проверьте доступ к huggingface.co и свободное место в %LOCALAPPDATA%, затем повторите запуск.", error_detail(error)) from error

    emit("stage", activity="load", model="GigaAM v4")
    try:
        options = SessionOptions()
        options.intra_op_num_threads = min(8, os.cpu_count() or 1)
        return load_model("gigaam-v4-e2e-ctc", path=location, quantization="int8",
                          providers=["CPUExecutionProvider"], sess_options=options)
    except Exception as error:
        raise Failure("GIGAAM-LOAD", "Не удалось открыть модель GigaAM v4. Проверьте доступ к папке models и повторите запуск.", error_detail(error)) from error


def gigaam_text(model, audio, offset):
    from faster_whisper.vad import VadOptions, get_speech_timestamps

    waveform = audio.astype("float32") / 32768.0
    try:
        intervals = get_speech_timestamps(
            waveform, VadOptions(min_silence_duration_ms=500, speech_pad_ms=150))
        lines = []
        for interval in intervals:
            start, end = interval["start"], interval["end"]
            text = model.recognize(waveform[start:end], sample_rate=RATE).strip()
            if text:
                lines.append(f"[{clock(offset + start / RATE)} – {clock(offset + end / RATE)}] {text}")
        return "\n".join(lines)
    except Exception as error:
        raise Failure("GIGAAM-TRANSCRIBE", "GigaAM v4 прервал распознавание. Повторите задание. Если ошибка повторится, скопируйте диагностику.", error_detail(error)) from error


def api_text(client, audio, language, model):
    import httpx

    wav = io.BytesIO()
    with wave.open(wav, "wb") as handle:
        handle.setparams((1, 2, RATE, 0, "NONE", "not compressed"))
        handle.writeframes(audio.astype("<i2", copy=False).tobytes())

    fields = {"model": model, "response_format": "json"}
    if language:
        fields["languages[]" if model == "gpt-transcribe" else "language"] = language
    for attempt in range(3):
        wav.seek(0)
        try:
            response = client.post(API_URL, data=fields,
                                   files={"file": ("audio.wav", wav, "audio/wav")})
        except httpx.TimeoutException as error:
            raise Failure("OPENAI-TIMEOUT", "Обмен с OpenAI занял слишком много времени. Проверьте соединение и повторите задание.", error_detail(error)) from error
        except httpx.RequestError as error:
            raise Failure("OPENAI-NETWORK", "Не удалось обменяться данными с OpenAI. Проверьте интернет, DNS и прокси, если он настроен.", error_detail(error)) from error
        status = response.status_code
        request_id = response.headers.get("x-request-id")
        detail = f"HTTP {status} · {model}" + (f" · Request ID {request_id}" if request_id else "")
        if response.is_success:
            try:
                payload = response.json()
                if not isinstance(payload, dict) or not isinstance(payload.get("text"), str):
                    raise ValueError("missing text field")
            except ValueError as error:
                raise Failure("OPENAI-RESPONSE", "OpenAI ответил, но в ответе нет расшифровки. Повторите задание или выберите другую модель.", detail) from error
            usage = payload.get("usage")
            usage = usage if isinstance(usage, dict) else {}
            billed = usage.get("seconds") if usage.get("type") == "duration" else None
            valid_duration = isinstance(billed, (int, float)) and not isinstance(billed, bool) and 0 <= billed < math.inf
            return payload["text"].strip(), billed if valid_duration else len(audio) / RATE
        try:
            body = response.json()
        except ValueError:
            body = None
        entry = body.get("error") if isinstance(body, dict) else None
        code = entry.get("code") if isinstance(entry, dict) else None
        if isinstance(code, str):
            detail += f" · {code}"
        if code == "insufficient_quota":
            raise Failure("OPENAI-QUOTA", "OpenAI сообщает, что квота исчерпана. Проверьте баланс и лимиты API-проекта.", detail)
        if code == "unsupported_country_region_territory":
            raise Failure("OPENAI-REGION", "OpenAI сообщил об ограничении доступа для региона. Проверьте список поддерживаемых стран OpenAI API или выберите NVIDIA GPU.", detail)
        if status in (429, 500, 502, 503, 504) and attempt < 2:
            time.sleep(2 ** attempt)
            continue
        actions = {
            400: "OpenAI отклонил параметры или аудио. Проверьте запись и выбранный язык или попробуйте другую модель.",
            401: "OpenAI отклонил ключ. Вставьте действующий ключ проекта в настройках.",
            403: "OpenAI отказал в доступе к распознаванию. Проверьте разрешения ключа и проекта.",
            404: "Выбранная модель недоступна. Обновите список моделей и выберите другую.",
            413: "OpenAI отклонил размер отправленной части аудио. Попробуйте запись меньшего размера или режим NVIDIA GPU.",
            429: "Превышена частота запросов OpenAI. Подождите немного и повторите задание.",
        }
        message = actions.get(status, "Сбой на стороне OpenAI. Проверьте status.openai.com и повторите задание позже."
                              if status >= 500 else "OpenAI отклонил запрос. Скопируйте код HTTP и Request ID для поиска или обращения в поддержку.")
        raise Failure(f"OPENAI-{status}", message, detail)


def run(job):
    if job.get("action") == "probe":
        emit("probe", **gpu_status(job["home"], job["data"], cuda_library_paths(job["home"], job["data"])))
        emit("done")
        return

    try:
        import av
    except (ImportError, OSError) as error:
        raise Failure("ENGINE-MEDIA", "Не загрузился компонент чтения аудио и видео. Проверьте Microsoft Visual C++ Redistributable x64. При необходимости переустановите ГОВОРИ! или распакуйте Portable целиком.", error_detail(error)) from error

    try:
        container = av.open(job["path"])
    except (av.FFmpegError, OSError) as error:
        raise audio_failure(error) from error
    with container:
        if not container.streams.audio:
            raise Failure("AUDIO-NO-TRACK", "В файле нет звуковой дорожки. Выберите запись со звуком или заново экспортируйте видео вместе с аудио.")
        stream = container.streams.audio[0]
        duration = (float(stream.duration * stream.time_base)
                    if stream.duration and stream.time_base else (container.duration or 0) / av.time_base)

        if job["mode"] == "api":
            import httpx

            with httpx.Client(headers={"Authorization": "Bearer " + job["key"]},
                              timeout=httpx.Timeout(180, connect=15)) as client:
                transcribe(container, stream, duration, job["language"], client=client, model=job["model"])
        elif job["mode"] == "gigaam":
            transcribe(container, stream, duration, "", gigaam=gigaam_engine(job), model="GigaAM v4")
        else:
            with gpu_engine(job) as (pipeline, batch_size, name):
                transcribe(container, stream, duration, job["language"], pipeline=pipeline,
                           batch_size=batch_size, model=name)


def transcribe(container, stream, duration, language, pipeline=None, client=None, model=None,
               batch_size=16, gigaam=None):
    processed = 0
    billed = 0.0
    chunk_seconds = 30 if gigaam is not None else 120 if client else 180
    for index, audio in enumerate(audio_blocks(container, stream, chunk_seconds), 1):
        offset = processed / RATE
        processed += len(audio)
        end = processed / RATE
        emit("stage", activity="chunk", index=index, start=clock(offset)[:-3], end=clock(end)[:-3])
        if client:
            text, seconds = api_text(client, audio, language, model)
            billed += seconds
            if text:
                text = f"[{clock(offset)} – {clock(end)}] {text}\n"
        elif gigaam is not None:
            text = gigaam_text(gigaam, audio, offset)
        else:
            text = gpu_text(pipeline, audio, language, offset, batch_size)
        if text:
            emit("text", value=text)
        emit("progress", value=min(99, int(end * 100 / duration)) if duration > 0 else -1)
    if not processed:
        raise Failure("AUDIO-EMPTY", "В звуковой дорожке нет аудиоданных. Проверьте, что запись воспроизводится и слышна.")
    emit("done", billedSeconds=billed, model=model)


if __name__ == "__main__":
    try:
        run(json.loads(sys.stdin.readline()))
    except Exception as error:
        failure = error if isinstance(error, Failure) else Failure(
            "ENGINE-UNEXPECTED", "Движок прервал работу. Повторите задание. Если сбой повторится, скопируйте диагностику для поиска.", error_detail(error))
        emit("error", value=str(failure))
        sys.exit(1)
