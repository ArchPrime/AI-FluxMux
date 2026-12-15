import argparse
import csv
import json
import random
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
def build_unique_prompt(target_tokens: int, seed: int) -> str:
    """Generates non-repeating prose to avoid prefix-cache hits and unrealistic MTP loops."""
    if target_tokens <= 0:
        return "Write a concise technical explanation of memory bandwidth bottlenecks in GPU inference."

    rng = random.Random(seed)
    vocab = [
        "matrix", "tensor", "kernel", "cache", "buffer", "latency", "throughput", "page",
        "block", "stream", "vector", "register", "shader", "warp", "thread", "memory",
        "