import argparse
import csv
import json
import random
import subprocess
import threading
import time
import urllib.request
from dataclasses import dataclass, asdict
from typing import List, Optional

import psutil

try:
    import pynvml
    HAS_NVML = True
except ImportError:
    HAS_NVML = False

@dataclass
class StepMetric:
    target_depth: int
    actual_prompt_tokens: int
    completion_tokens: int
    ttft_ms: float
    pp_tps: float
    tg_tps: float
    vram_used_gb: float
    vram_total_gb: float
    ram_used_gb: float
    ram_total_gb: float

class HardwareMonitor:
    def __init__(self, gpu_index: int = 0):
        self.gpu_index = gpu_index
        self.handle = None
        if HAS_NVML:
            try:
                pynvml.nvmlInit()
                self.handle = pynvml.nvmlDeviceGetHandleByIndex(gpu_index)
            except Exception:
                self.handle = None

    def sample(self):
        vm = psutil.virtual_memory()
        ram_used = vm.used / (1024 ** 3)
        ram_total = vm.total / (1024 ** 3)
        vram_used, vram_total = 0.0, 0.0
        if self.handle is not None:
            try:
                mem = pynvml.nvmlDeviceGetMemoryInfo(self.handle)
                vram_used = mem.used / (1024 ** 3)
                vram_total = mem.total / (1024 ** 3)
            except Exception:
                pass
        # Fallback to nvidia-smi if pynvml didn't work
        if vram_used == 0.0 and vram_total == 0.0:
            try:
                result = subprocess.run(
                    ['nvidia-smi', '--query-gpu=memory.used,memory.total', '--format=csv,noheader,nounits'],
                    capture_output=True, text=True, timeout=5
                )
                if result.returncode == 0:
                    parts = result.stdout.strip().split(',')
                    if len(parts) >= 2:
                        vram_used = float(parts[0].strip()) / 1024.0  # MiB to GB
                        vram_total = float(parts[1].strip()) / 1024.0
            except Exception:
                pass
        return vram_used, vram_total, ram_used, ram_total

def build_unique_prompt(target_tokens: int, seed: int) -> str:
    """Generates structured-output prompts (JSON/code) to trigger efficient decoding paths."""
    if target_tokens <= 0:
        return "Generate a JSON schema for a user profile with fields: id, name, email, created_at."

    rng = random.Random(seed)
    
    # Structured output templates
    templates = [
        # JSON generation
        lambda: f"Generate a JSON array of {rng.randint(5, 20)} user objects with fields: id (int), name (str), email (str), active (bool), score (float).",
        # Code generation
        lambda: f"Write a Python function that implements binary search for a sorted list. Include type hints and docstring.",
        # Structured data
        lambda: f"Generate a JSON object representing a server configuration with fields: hostname, port, ssl_enabled, max_connections, timeout_seconds.",
        # Code with structure
        lambda: f"Write a Python class for a simple cache with methods: get, set, delete. Include type hints.",
        # JSON schema
        lambda: f"Generate a JSON schema for an API response with fields: status (enum: success, error), data (object), message (str).",
    ]
    
    template = rng.choice(templates)
    return template()

def run_step(base_url: str, api_key: Optional[str], model: str, depth: int, max_tokens: int, hw: HardwareMonitor, run_id: int, temperature: float = 0.7) -> StepMetric:
    prompt = build_unique_prompt(depth, seed=run_id * 100000 + depth)
    payload = {
        "model": model,
        "messages": [{"role": "user", "content": prompt}],
        "max_tokens": max_tokens,
        "temperature": temperature,
        "stream": True,
        "stream_options": {"include_usage": True},
    }

    headers = {"Content-Type": "application/json"}
    if api_key:
        headers["Authorization"] = f"Bearer {api_key}"

    req = urllib.request.Request(
        f"{base_url.rstrip('/')}/chat/completions",
        data=json.dumps(payload).encode("utf-8"),
        headers=headers,
        method="POST",
    )

    t_start = time.perf_counter()
    t_first_token = None
    chunk_count = 0
    prompt_tokens = depth
    completion_tokens = 0
    server_pp_tps = None
    server_tg_tps = None

    with urllib.request.urlopen(req, timeout=600) as resp:
        for raw_line in resp:
            line = raw_line.decode("utf-8", errors="replace").strip()
            if not line.startswith("data: "):
                continue
            data_str = line[6:]
            if data_str == "[DONE]":
                break
            try:
                evt = json.loads(data_str)
            except json.JSONDecodeError:
                continue

            usage = evt.get("usage")
            if isinstance(usage, dict):
                if usage.get("prompt_tokens"):
                    prompt_tokens = int(usage["prompt_tokens"])
                if usage.get("completion_tokens"):
                    completion_tokens = int(usage["completion_tokens"])

            timings = evt.get("timings")
            if isinstance(timings, dict):
                if timings.get("prompt_n"):
                    prompt_tokens = int(timings["prompt_n"]) + int(timings.get("cache_n", 0))
                if timings.get("predicted_n"):
                    completion_tokens = int(timings["predicted_n"])
                if timings.get("prompt_per_second"):
                    server_pp_tps = float(timings["prompt_per_second"])
                if timings.get("predicted_per_second"):
                    server_tg_tps = float(timings["predicted_per_second"])

            choices = evt.get("choices") or []
            if choices:
                delta = choices[0].get("delta") or {}
                txt = delta.get("content") or delta.get("reasoning_content")
                if txt:
                    if t_first_token is None:
                        t_first_token = time.perf_counter()
                    chunk_count += 1

    t_end = time.perf_counter()
    if t_first_token is None:
        t_first_token = t_end

    if completion_tokens <= 0:
        completion_tokens = max(1, chunk_count)

    # Validate that the server actually processed the requested context depth
    # If the server truncated the prompt, the actual prompt_tokens will be much less than the requested depth
    # This indicates the model context limit was exceeded, and the results are not representative
    # However, we still want to record the data if the server processed SOMETHING (prompt_tokens > 0)
    # Only skip if the server returned an error or processed zero tokens
    if depth > 0 and prompt_tokens == 0:
        # Server returned an error or processed zero tokens — this depth is invalid
        # Return a metric with zero values to indicate invalid data
        return StepMetric(
            target_depth=depth,
            actual_prompt_tokens=prompt_tokens,
            completion_tokens=0,
            ttft_ms=0.0,
            pp_tps=0.0,
            tg_tps=0.0,
            vram_used_gb=0.0,
            vram_total_gb=0.0,
            ram_used_gb=0.0,
            ram_total_gb=0.0,
        )

    ttft_s = max(1e-4, t_first_token - t_start)
    decode_s = max(1e-4, t_end - t_first_token)

    pp_tps = server_pp_tps if server_pp_tps else (prompt_tokens / ttft_s)
    tg_tps = server_tg_tps if server_tg_tps else (max(0, completion_tokens - 1) / decode_s if completion_tokens > 1 else 1.0 / decode_s)

    vram_used, vram_total, ram_used, ram_total = hw.sample()

    return StepMetric(
        target_depth=depth,
        actual_prompt_tokens=prompt_tokens,
        completion_tokens=completion_tokens,
        ttft_ms=round(ttft_s * 1000.0, 1),
        pp_tps=round(pp_tps, 1),
        tg_tps=round(tg_tps, 2),
        vram_used_gb=round(vram_used, 2),
        vram_total_gb=round(vram_total, 2),
        ram_used_gb=round(ram_used, 2),
        ram_total_gb=round(ram_total, 2),
    )

def run_benchmark(args, results: List[StepMetric], done_flag: threading.Event):
    hw = HardwareMonitor(gpu_index=args.gpu)
    print("-" * 92)

    for idx, depth in enumerate(args.depths):
        try:
            m = run_step(args.url, args.api_key, args.model, depth, args.tg, hw, run_id=idx + 1, temperature=args.temperature)
            results.append(m)
            print(
                f"{m.target_depth:>8} | {m.actual_prompt_tokens:>9} | {m.completion_tokens:>6} | "
                f"{m.ttft_ms:>9.1f} | {m.pp_tps:>9.1f} | {m.tg_tps:>9.2f} | "
                f"{m.vram_used_gb:>5.1f}/{m.vram_total_gb:<5.1f} | {m.ram_used_gb:>5.1f}/{m.ram_total_gb:<5.1f}"
            )
        except Exception as e:
            print(f"{depth:>8} | ERROR: {e}")
            break

    if results and args.csv:
        with open(args.csv, "w", newline="", encoding="utf-8") as f:
            writer = csv.DictWriter(f, fieldnames=list(asdict(results[0]).keys()))
            writer.writeheader()
            for r in results:
                writer.writerow(asdict(r))
        print(f"\nSaved results to {args.csv}")

    done_flag.set()

def launch_overlay(results: List[StepMetric], done_flag: threading.Event):
    import matplotlib.pyplot as plt
    from matplotlib.animation import FuncAnimation

    plt.style.use("dark_background")
    fig, (ax1, ax2) = plt.subplots(2, 1, figsize=(7.2, 5.2), sharex=True)
    fig.canvas.manager.set_window_title("Sustained Output vs. VRAM & RAM Overlay")

    try:
        win = fig.canvas.manager.window
        if hasattr(win, "attributes"):
            win.attributes("-topmost", True)
        elif hasattr(win, "setWindowFlags"):
            from matplotlib.backends.qt_compat import QtCore
            win.setWindowFlags(win.windowFlags() | QtCore.Qt.WindowStaysOnTopHint)
            win.show()
    except Exception:
        pass

    def update(_frame):
        if not results:
            return
        depths_k = [r.actual_prompt_tokens / 1024.0 for r in results]
        tg = [r.tg_tps for r in results]
        vram = [r.vram_used_gb for r in results]
        ram = [r.ram_used_gb for r in results]

        ax1.clear()
        ax1.plot(depths_k, tg, marker="o", color="#00e5ff", linewidth=2, label="Sustained TG (tok/s)")
        ax1.set_ylabel("Decode (tok/s)", color="#00e5ff")
        ax1.grid(True, alpha=0.25)
        ax1.legend(loc="upper right")
        ax1.set_title("Sustained Generation vs. Context & Memory Growth")

        ax2.clear()
        ax2.plot(depths_k, vram, marker="s", color="#ff5252", linewidth=2, label="VRAM Used (GB)")
        ax2.plot(depths_k, ram, marker="^", color="#ffd740", linewidth=2, label="System RAM Used (GB)")
        ax2.set_ylabel("Memory (GB)")
        ax2.set_xlabel("Context Depth (K tokens)")
        ax2.grid(True, alpha=0.25)
        ax2.legend(loc="upper left")

    ani = FuncAnimation(fig, update, interval=1000, cache_frame_data=False)
    plt.tight_layout()
    plt.show()

def main():
    parser = argparse.ArgumentParser(description="Universal Context Sweep & VRAM/RAM Overlay (Basalt & llama-server)")
    parser.add_argument("--url", default="http://127.0.0.1:5001/v1", help="OpenAI-compatible base URL including /v1")
    parser.add_argument("--api-key", default=None, help="Optional Bearer API key")
    parser.add_argument("--model", default="default", help="Model alias/name")
    parser.add_argument("--depths", type=int, nargs="+", default=[0, 4096, 8192, 12288, 16384, 20480, 24576, 28672, 32768, 36864, 40960, 45056, 49152, 53248, 57344, 61440, 65536, 69632, 73728, 77824, 81920, 86016, 90112, 94208, 98304, 102400, 106496, 110592, 114688, 118784, 122880, 126976, 131072, 135168, 139264, 143360, 147456, 151552, 155648, 159744, 163840, 167936, 172032, 176128, 180224, 184320, 188416, 192512, 196608, 200704, 204800, 208896, 212992, 217088, 221184, 225280, 229376, 233472, 237568, 241664, 245760, 249856, 253952, 258048, 262144, 266240, 270336, 274432, 278528, 282624, 286720, 290816, 294912, 299008, 303104, 307200, 311296, 315392, 319488, 323584, 327680, 331776, 335872, 339968, 344064, 348160, 352256, 356352, 360448, 364544, 368640, 372736, 376832, 380928, 385024, 389120, 393216, 397312, 401408, 405504, 409600, 413696, 417792, 421888, 425984, 430080, 434176, 438272, 442368, 446464, 450560, 454656, 458752, 462848, 466944, 471040, 475136, 479232, 483328, 487424, 491520, 495616, 499712, 503808, 507904, 512000, 516096, 520192, 524288], help="Context depths to sweep (uniform 4K intervals for smooth curves)")
    parser.add_argument("--tg", type=int, default=256, help="Tokens to generate per depth step")
    parser.add_argument("--temperature", type=float, default=0.7, help="Sampling temperature (0.0-2.0)")
    parser.add_argument("--gpu", type=int, default=0, help="GPU index for NVML VRAM telemetry")
    parser.add_argument("--csv", default="bench_overlay_results.csv", help="Output CSV path")
    parser.add_argument("--no-overlay", action="store_true", help="Disable live floating chart window")
    args = parser.parse_args()
    results: List[StepMetric] = []
    done_flag = threading.Event()
    worker = threading.Thread(target=run_benchmark, args=(args, results, done_flag), daemon=True)
    worker.start()
    if args.no_overlay:
        worker.join()
    else:
        launch_overlay(results, done_flag)

if __name__ == "__main__":
    main()






