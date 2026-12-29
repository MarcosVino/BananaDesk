"""
BananaVox / VoxDeck — Ultra-Natural Zero-Shot AI Voice Cloning Server (R$ 0,00 local GPU)
Three local NVIDIA CUDA FP16 quality modes:
  - 'ultra' (Default): Seed-VC v2 44.1kHz 128-band BigVGAN-v2 + 17-layer 768-dim U-DiT
                       + Whisper-Small + RMVPE F0 (preserves your real laughs, emotion & inflection!)
  - 'hd':              Seed-VC v2 22kHz BigVGAN-v2 + 13-layer WaveNet + Whisper-Small (auto prosody)
  - 'fast':            Seed-VC Tiny 22kHz HiFT-GAN + XLSR-300M (lowest latency)

Supports multi-segment averaged CAMPPlus speaker embeddings (up to 60s harvested from full lives)
and studio reference conditioning for maximum human realism.
"""
import argparse
import importlib.machinery
import json
import os
import socket
import struct
import sys
import threading
import time
import types
import warnings

os.environ.setdefault("OMP_NUM_THREADS", "4")
os.environ.setdefault("TORCH_FORCE_NO_WEIGHTS_ONLY_LOAD", "1")
os.environ.setdefault("TQDM_DISABLE", "1")
warnings.simplefilter("ignore")

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
SEED_VC_DIR = os.path.join(SCRIPT_DIR, "seed-vc")
if SEED_VC_DIR not in sys.path:
    sys.path.insert(0, SEED_VC_DIR)
os.chdir(SEED_VC_DIR)

import numpy as np
import soundfile as sf
from scipy.signal import butter, filtfilt, sosfilt, sosfilt_zi
import torch
import torch.nn.functional as F
import torchaudio
import torchaudio.transforms as tat
import yaml

# Pure-PyTorch/NumPy stubs for training-only or librosa utility imports (zero numba/matplotlib bloat)
def _stub_mod(name: str):
    if name not in sys.modules:
        m = types.ModuleType(name)
        m.__spec__ = importlib.machinery.ModuleSpec(name, None)
        sys.modules[name] = m
    return sys.modules[name]


def _pad_center(data, *, size, axis=-1, **kwargs):
    data = np.asarray(data)
    n = data.shape[axis]
    lpad = int((size - n) // 2)
    if lpad < 0:
        raise ValueError(f"Target size ({size}) must be >= input size ({n})")
    widths = [(0, 0)] * data.ndim
    widths[axis] = (lpad, int(size - n - lpad))
    return np.pad(data, widths, mode=kwargs.get("mode", "constant"))


def _tiny(x):
    x = np.asarray(x)
    return float(np.finfo(x.dtype).tiny) if np.issubdtype(x.dtype, np.floating) else float(np.finfo(np.float32).tiny)


def _librosa_mel(sr=22050, n_fft=2048, n_mels=128, fmin=0.0, fmax=None, htk=False, norm="slaney"):
    fb = torchaudio.functional.melscale_fbanks(
        n_freqs=int(n_fft) // 2 + 1,
        f_min=float(fmin),
        f_max=float(sr / 2.0 if fmax is None else fmax),
        n_mels=int(n_mels),
        sample_rate=int(sr),
        norm="slaney" if norm == "slaney" else None,
        mel_scale="htk" if htk else "slaney",
    ).T.contiguous().numpy()
    return fb.astype(np.float32)


_stub_mod("dac")
_stub_mod("dac.nn")
_stub_mod("dac.nn.quantize").VectorQuantize = object
_stub_mod("matplotlib").use = lambda *a, **k: None
_stub_mod("matplotlib.pylab")
_stub_mod("librosa")
_lu = _stub_mod("librosa.util")
_lu.normalize = lambda x, *a, **k: x / (np.max(np.abs(x)) + 1e-8)
_lu.pad_center = _pad_center
_lu.tiny = _tiny
_stub_mod("librosa.filters").mel = _librosa_mel

from hf_utils import load_custom_model_from_hf
from modules.campplus.DTDNN import CAMPPlus
from modules.commons import build_model, load_checkpoint, recursive_munch

_MEL_BASIS_CACHE: dict[str, torch.Tensor] = {}
_HANN_WIN_CACHE: dict[str, torch.Tensor] = {}

BUS_SR = 48000

OP_AUDIO_CHUNK = 0x01
OP_SET_REFERENCE = 0x02
OP_UPDATE_PARAMS = 0x03
OP_OFFLINE_CLONE = 0x04
OP_PING_STATUS = 0x05
OP_SHUTDOWN = 0xFF


def log(msg: str) -> None:
    print(f"[BananaVox-AI] {msg}", flush=True)


def mel_spectrogram(y, n_fft, num_mels, sampling_rate, hop_size, win_size, fmin, fmax, center=False):
    key = f"{sampling_rate}_{n_fft}_{num_mels}_{fmax}_{y.device}"
    if key not in _MEL_BASIS_CACHE:
        fb = torchaudio.functional.melscale_fbanks(
            n_freqs=n_fft // 2 + 1,
            f_min=float(fmin),
            f_max=float(sampling_rate / 2.0 if fmax is None else fmax),
            n_mels=int(num_mels),
            sample_rate=int(sampling_rate),
            norm="slaney",
            mel_scale="slaney",
        ).T.contiguous()
        _MEL_BASIS_CACHE[key] = fb.float().to(y.device)
        _HANN_WIN_CACHE[key] = torch.hann_window(win_size).to(y.device)

    pad = int((n_fft - hop_size) / 2)
    y = F.pad(y.unsqueeze(1), (pad, pad), mode="reflect").squeeze(1)
    spec = torch.view_as_real(
        torch.stft(
            y, n_fft, hop_length=hop_size, win_length=win_size,
            window=_HANN_WIN_CACHE[key], center=center, pad_mode="reflect",
            normalized=False, onesided=True, return_complex=True,
        )
    )
    spec = torch.sqrt(spec.pow(2).sum(-1) + 1e-9)
    spec = torch.matmul(_MEL_BASIS_CACHE[key], spec)
    return torch.log(torch.clamp(spec, min=1e-5))


def soft_limit(x: np.ndarray, knee: float = 0.72, ceiling: float = 0.90) -> np.ndarray:
    abs_x = np.abs(x)
    over = abs_x > knee
    if not np.any(over):
        return x
    y = x.copy()
    headroom = max(1e-4, ceiling - knee)
    excess = (abs_x[over] - knee) / headroom
    y[over] = np.sign(x[over]) * (knee + headroom * np.tanh(excess))
    return y


def clean_full_reference(audio: np.ndarray, sr: int) -> np.ndarray:
    """Clean & normalize the full reference track (up to 60s+) without cutting it short yet."""
    x = np.asarray(audio, dtype=np.float32)
    if x.ndim > 1:
        x = x.mean(axis=1)
    x = np.nan_to_num(x, nan=0.0, posinf=0.0, neginf=0.0)
    if len(x) < sr // 2:
        return x

    x = x - float(np.mean(x))
    try:
        b, a = butter(2, 70.0 / (0.5 * sr), btype="highpass")
        x = filtfilt(b, a, x).astype(np.float32)
    except Exception:
        pass

    peak = float(np.max(np.abs(x)))
    if peak > 1e-4:
        active = np.where(np.abs(x) > 0.015 * peak)[0]
        if len(active) > sr // 2:
            pad = int(0.08 * sr)
            x = x[max(0, int(active[0]) - pad): min(len(x), int(active[-1]) + pad)]

    active_mask = np.abs(x) > 0.015 * max(float(np.max(np.abs(x))), 1e-4)
    ref_rms = float(np.sqrt(np.mean(x[active_mask] ** 2) + 1e-9)) if np.any(active_mask) else float(np.sqrt(np.mean(x * x) + 1e-9))
    if ref_rms > 1e-5:
        x = x * min(8.0, 0.126 / ref_rms)  # -18 dBFS studio RMS
    return np.ascontiguousarray(soft_limit(x, knee=0.72, ceiling=0.88), dtype=np.float32)


def pick_best_prompt_window(cleaned: np.ndarray, sr: int, max_prompt_s: float) -> np.ndarray:
    """Selects the cleanest, highest-speech-density contiguous passage for DiT mel conditioning."""
    target_len = int(sr * max_prompt_s)
    if len(cleaned) <= target_len:
        x = cleaned.copy()
    else:
        hop = max(1, int(0.25 * sr))
        frame = int(0.04 * sr)
        global_rms = float(np.sqrt(np.mean(cleaned * cleaned) + 1e-9))
        speech_thresh = max(0.012, global_rms * 0.28)
        best_score = -1.0
        best_start = 0
        for st in range(0, len(cleaned) - target_len + 1, hop):
            seg = cleaned[st: st + target_len]
            n_f = len(seg) // frame
            if n_f <= 0:
                continue
            frames = seg[: n_f * frame].reshape(n_f, frame)
            f_rms = np.sqrt(np.mean(frames * frames, axis=1) + 1e-12)
            active_ratio = float(np.mean(f_rms > speech_thresh))
            crest_penalty = 1.0 / (1.0 + max(0.0, float(np.max(np.abs(seg))) - 0.94) * 4.0)
            score = active_ratio * crest_penalty
            if score > best_score:
                best_score = score
                best_start = st
        x = cleaned[best_start: best_start + target_len].copy()

    fade = min(int(0.015 * sr), len(x) // 8)
    if fade > 4:
        ramp = np.linspace(0.0, 1.0, fade, dtype=np.float32)
        x[:fade] *= ramp
        x[-fade:] *= ramp[::-1]
    return np.ascontiguousarray(x, dtype=np.float32)


def recv_exact(conn: socket.socket, n: int) -> bytes:
    chunks = bytearray()
    while len(chunks) < n:
        part = conn.recv(n - len(chunks))
        if not part:
            raise EOFError("Connection closed")
        chunks.extend(part)
    return bytes(chunks)


def send_frame(conn: socket.socket, opcode: int, payload: bytes) -> None:
    conn.sendall(struct.pack("<BI", opcode, len(payload)) + payload)


class SeedVcEngine:
    def __init__(self, quality: str = "ultra", fp16: bool = True):
        self.quality = quality if quality in ("ultra", "hd", "fast") else "ultra"
        self.device = torch.device("cuda:0" if torch.cuda.is_available() else "cpu")
        self.fp16 = fp16 and self.device.type == "cuda"
        if self.device.type == "cuda":
            torch.backends.cuda.matmul.allow_tf32 = True
            torch.backends.cudnn.allow_tf32 = True
            torch.backends.cudnn.benchmark = False
            torch.set_float32_matmul_precision("high")
        self.gpu_name = torch.cuda.get_device_name(0) if self.device.type == "cuda" else "CPU"
        labels = {
            "ultra": "Ultra 44.1kHz (Whisper + 17L DiT + RMVPE F0 + BigVGAN 44k)",
            "hd": "Estúdio HD 22kHz (Whisper + WaveNet + BigVGAN 22k)",
            "fast": "Rápido (XLSR-Tiny + HiFT)",
        }
        log(f"Carregando {labels[self.quality]} na {self.gpu_name}...")

        # 1. Load DiT checkpoint & config
        if self.quality == "ultra":
            dit_ckpt, dit_cfg = load_custom_model_from_hf(
                "Plachta/Seed-VC",
                "DiT_seed_v2_uvit_whisper_base_f0_44k_bigvgan_pruned_ft_ema_v2.pth",
                "config_dit_mel_seed_uvit_whisper_base_f0_44k.yml",
            )
        elif self.quality == "hd":
            dit_ckpt, dit_cfg = load_custom_model_from_hf(
                "Plachta/Seed-VC",
                "DiT_seed_v2_uvit_whisper_small_wavenet_bigvgan_pruned.pth",
                "config_dit_mel_seed_uvit_whisper_small_wavenet.yml",
            )
        else:
            dit_ckpt, dit_cfg = load_custom_model_from_hf(
                "Plachta/Seed-VC",
                "DiT_uvit_tat_xlsr_ema.pth",
                "config_dit_mel_seed_uvit_xlsr_tiny.yml",
            )

        with open(dit_cfg, "r", encoding="utf-8") as f:
            cfg = yaml.safe_load(f)

        model_params = recursive_munch(cfg["model_params"])
        model_params.dit_type = "DiT"
        self.f0_condition = bool(getattr(model_params.DiT, "f0_condition", False))
        self.model = build_model(model_params, stage="DiT")
        self.model, _, _, _ = load_checkpoint(
            self.model, None, dit_ckpt, load_only_params=True, ignore_modules=[], is_distributed=False
        )
        for k in self.model:
            self.model[k].eval().to(self.device)
        self.model.cfm.estimator.setup_caches(max_batch_size=1, max_seq_length=8192)

        spect = cfg["preprocess_params"]["spect_params"]
        self.sr = int(cfg["preprocess_params"]["sr"])  # 44100 in ultra, 22050 in hd/fast
        self.hop_length = int(spect["hop_length"])       # 512 in ultra, 256 in hd/fast
        self.mel_fn_args = {
            "n_fft": int(spect["n_fft"]),
            "win_size": int(spect["win_length"]),
            "hop_size": self.hop_length,
            "num_mels": int(spect["n_mels"]),
            "sampling_rate": self.sr,
            "fmin": int(spect.get("fmin", 0)),
            "fmax": None if spect.get("fmax", "None") == "None" else int(spect["fmax"]),
            "center": False,
        }

        # 2. RMVPE F0 Pitch Extractor (Ultra 44.1kHz mode — preserves real laughs, questions & emotion!)
        self.f0_extractor = None
        if self.f0_condition:
            from modules.rmvpe import RMVPE
            log("Carregando RMVPE (expressão vocal e tom humano)...")
            rmvpe_path = load_custom_model_from_hf("lj1995/VoiceConversionWebUI", "rmvpe.pt", None)
            self.f0_extractor = RMVPE(rmvpe_path, is_half=False, device=self.device)

        # 3. Speaker timbre encoder (CAMPPlus)
        camp_ckpt = load_custom_model_from_hf("funasr/campplus", "campplus_cn_common.bin", None)
        self.campplus = CAMPPlus(feat_dim=80, embedding_size=192)
        self.campplus.load_state_dict(torch.load(camp_ckpt, map_location="cpu", weights_only=True))
        self.campplus.eval().to(self.device)

        # 4. Vocoder: NVIDIA BigVGAN v2 (44kHz 128-band / 22kHz 80-band) or HiFT-GAN
        vocoder_type = model_params.vocoder.type
        if vocoder_type == "bigvgan":
            from modules.bigvgan import bigvgan
            log(f"Carregando {model_params.vocoder.name}...")
            bg = bigvgan.BigVGAN.from_pretrained(model_params.vocoder.name, use_cuda_kernel=False)
            bg.remove_weight_norm()
            self.vocoder = bg.eval().to(self.device)
        else:
            from modules.hifigan.f0_predictor import ConvRNNF0Predictor
            from modules.hifigan.generator import HiFTGenerator
            with open(os.path.join(SEED_VC_DIR, "configs", "hifigan.yml"), "r", encoding="utf-8") as f:
                hift_cfg = yaml.safe_load(f)
            self.vocoder = HiFTGenerator(
                **hift_cfg["hift"], f0_predictor=ConvRNNF0Predictor(**hift_cfg["f0_predictor"])
            )
            hift_ckpt = load_custom_model_from_hf("FunAudioLLM/CosyVoice-300M", "hift.pt", None)
            self.vocoder.load_state_dict(torch.load(hift_ckpt, map_location="cpu", weights_only=True))
            try:
                self.vocoder.remove_weight_norm()
            except Exception:
                pass
            self.vocoder.eval().to(self.device)

        # 5. Semantic speech encoder: Whisper-Small (Ultra & HD) or XLSR-300M (Fast)
        self.tokenizer_type = model_params.speech_tokenizer.type
        if self.tokenizer_type == "whisper":
            from transformers import AutoFeatureExtractor, WhisperModel
            w_name = model_params.speech_tokenizer.name
            log(f"Carregando {w_name}...")
            w_model = WhisperModel.from_pretrained(
                w_name, torch_dtype=torch.float16 if self.fp16 else torch.float32
            ).to(self.device)
            del w_model.decoder
            self.whisper_encoder = w_model.encoder.eval()
            self.whisper_model = w_model.eval()
            self.whisper_fe = AutoFeatureExtractor.from_pretrained(w_name)
            self.wav2vec = None
        else:
            from transformers import Wav2Vec2Model
            xlsr_name = cfg["model_params"]["speech_tokenizer"]["name"]
            out_layer = int(cfg["model_params"]["speech_tokenizer"]["output_layer"])
            self.wav2vec = Wav2Vec2Model.from_pretrained(xlsr_name)
            self.wav2vec.encoder.layers = self.wav2vec.encoder.layers[:out_layer]
            self.wav2vec.eval().to(self.device)
            if self.fp16:
                self.wav2vec = self.wav2vec.half()
            self.whisper_encoder = None
            self.whisper_model = None
            self.whisper_fe = None

        # GPU resamplers
        self.resamp_48_to_16 = tat.Resample(BUS_SR, 16000).to(self.device)
        self.resamp_model_to_48 = tat.Resample(self.sr, BUS_SR).to(self.device)
        self.resamp_model_to_16 = tat.Resample(self.sr, 16000).to(self.device)

        # Streaming defaults tuned per quality tier
        if self.quality == "ultra":
            self.diffusion_steps = 10
            self.cfg_rate = 0.65
            self.temperature = 0.85
            self.max_prompt_s = 6.0
            self.block_time = 0.90
            self.crossfade_time = 0.10
            self.extra_time_ce = 2.4
            self.extra_time = 1.00
            self.extra_time_right = 0.10
        elif self.quality == "hd":
            self.diffusion_steps = 8
            self.cfg_rate = 0.65
            self.temperature = 0.88
            self.max_prompt_s = 5.0
            self.block_time = 0.80
            self.crossfade_time = 0.08
            self.extra_time_ce = 2.4
            self.extra_time = 1.00
            self.extra_time_right = 0.08
        else:
            self.diffusion_steps = 6
            self.cfg_rate = 0.55
            self.temperature = 0.90
            self.max_prompt_s = 3.5
            self.block_time = 0.36
            self.crossfade_time = 0.06
            self.extra_time_ce = 1.6
            self.extra_time = 0.45
            self.extra_time_right = 0.06

        self.auto_f0_adjust = True
        self.pitch_shift = 0.0
        self.ref_median_log_f0: float | None = None
        self.user_log_f0_ema: float | None = None

        self.vad_threshold = 10.0 ** (-52.0 / 20.0)
        self._out_hpf_sos = butter(2, 65.0 / (0.5 * BUS_SR), btype="highpass", output="sos")
        self._out_hpf_zi = sosfilt_zi(self._out_hpf_sos) * 0.0
        self._was_sleeping = True
        self._rng = np.random.default_rng(42)

        self.reference_path = ""
        self.prompt_condition = None
        self.mel2 = None
        self.style2 = None
        self._warmed_up = False
        self._silent_blocks = 99
        self._init_stream_buffers(self.block_time)

        log(f"Motor {self.quality.upper()} ({self.sr}Hz) pronto! VRAM: {self.vram_mb()} MB")

    def vram_mb(self) -> int:
        if self.device.type != "cuda":
            return 0
        return int(torch.cuda.memory_allocated(0) // (1024 * 1024))

    def _to_mel(self, wave_sr: torch.Tensor) -> torch.Tensor:
        return mel_spectrogram(wave_sr, **self.mel_fn_args)

    @torch.inference_mode()
    def _semantic_fn(self, waves_16k: torch.Tensor, floor_std: float = 0.045) -> torch.Tensor:
        if self.tokenizer_type == "whisper":
            arr = waves_16k.squeeze(0).detach().cpu().numpy()
            ori_inputs = self.whisper_fe(
                [arr], return_tensors="pt", return_attention_mask=True, sampling_rate=16000
            )
            masked = self.whisper_model._mask_input_features(
                ori_inputs.input_features, attention_mask=ori_inputs.attention_mask
            ).to(device=self.device, dtype=self.whisper_encoder.dtype)
            out = self.whisper_encoder(
                masked,
                head_mask=None,
                output_attentions=False,
                output_hidden_states=False,
                return_dict=True,
            )
            s_ori = out.last_hidden_state.float()
            return s_ori[:, : waves_16k.size(-1) // 320 + 1]

        mean = waves_16k.mean(dim=-1, keepdim=True)
        std = torch.sqrt(waves_16k.var(dim=-1, keepdim=True, unbiased=False) + 1e-7)
        std = torch.clamp(std, min=floor_std)
        normed = torch.clamp((waves_16k - mean) / std, -4.5, 4.5)
        inp = normed.half() if self.fp16 else normed.float()
        return self.wav2vec(inp).last_hidden_state.float()

    @torch.inference_mode()
    def _compute_multi_segment_style(self, full_16k: torch.Tensor) -> torch.Tensor:
        """
        Computes a super-stable 192-dim CAMPPlus speaker identity by averaging embeddings
        across up to 8 diverse 4-second windows from the full reference/live harvest!
        """
        win = 16000 * 4
        total = full_16k.numel()
        if total <= int(win * 1.4):
            fbank = torchaudio.compliance.kaldi.fbank(
                full_16k.unsqueeze(0), num_mel_bins=80, dither=0, sample_frequency=16000
            )
            fbank = fbank - fbank.mean(dim=0, keepdim=True)
            return self.campplus(fbank.unsqueeze(0))

        n_segs = min(8, max(2, total // win))
        starts = np.linspace(0, max(0, total - win), n_segs, dtype=int)
        embs = []
        norms = []
        for st in starts:
            seg = full_16k[st: st + win]
            if float(seg.abs().max().item()) < 0.01:
                continue
            fbank = torchaudio.compliance.kaldi.fbank(
                seg.unsqueeze(0), num_mel_bins=80, dither=0, sample_frequency=16000
            )
            fbank = fbank - fbank.mean(dim=0, keepdim=True)
            emb = self.campplus(fbank.unsqueeze(0))
            embs.append(emb)
            norms.append(float(torch.linalg.norm(emb).item()))

        if not embs:
            fbank = torchaudio.compliance.kaldi.fbank(
                full_16k[:win].unsqueeze(0), num_mel_bins=80, dither=0, sample_frequency=16000
            )
            fbank = fbank - fbank.mean(dim=0, keepdim=True)
            return self.campplus(fbank.unsqueeze(0))

        mean_emb = torch.stack(embs, dim=0).mean(dim=0)
        target_norm = float(np.mean(norms))
        cur_norm = float(torch.linalg.norm(mean_emb).item())
        if cur_norm > 1e-6:
            mean_emb = mean_emb * (target_norm / cur_norm)
        log(f"Super-embedding CAMPPlus calculado sobre {len(embs)} segmentos ({total/16000:.1f}s de fala limpa)")
        return mean_emb

    def _init_stream_buffers(self, block_time: float) -> None:
        self.block_time = float(np.clip(block_time, 0.24, 1.40))
        self.zc = self.sr // 50  # 20ms in model sample rate (882 @ 44.1k, 441 @ 22.05k)
        self.block_frame = max(1, int(round(self.block_time * self.sr / self.zc))) * self.zc
        self.block_frame_16k = 320 * (self.block_frame // self.zc)
        self.crossfade_frame = max(1, int(round(self.crossfade_time * self.sr / self.zc))) * self.zc
        self.sola_buffer_frame = min(self.crossfade_frame, 6 * self.zc)
        self.sola_search_frame = self.zc
        self.extra_frame = int(round(self.extra_time_ce * self.sr / self.zc)) * self.zc
        self.extra_frame_right = max(1, int(round(self.extra_time_right * self.sr / self.zc))) * self.zc

        total_sr = (
            self.extra_frame
            + self.crossfade_frame
            + self.sola_search_frame
            + self.block_frame
            + self.extra_frame_right
        )
        len_16k = 320 * (total_sr // self.zc)
        self.input_wav_res = torch.randn(len_16k, device=self.device, dtype=torch.float32) * 1.5e-4
        self.sola_buffer = torch.zeros(self.sola_buffer_frame, device=self.device, dtype=torch.float32)
        self.skip_head = self.extra_frame // self.zc
        self.skip_tail = self.extra_frame_right // self.zc
        self.return_length = (self.block_frame + self.sola_buffer_frame + self.sola_search_frame) // self.zc

        lin = torch.linspace(0.0, 1.0, steps=self.sola_buffer_frame, device=self.device, dtype=torch.float32)
        self.fade_in = torch.sin(0.5 * np.pi * lin) ** 2
        self.fade_out = 1.0 - self.fade_in
        self._silent_blocks = 99
        self._was_sleeping = True
        self._out_hpf_zi = sosfilt_zi(self._out_hpf_sos) * 0.0

    @torch.inference_mode()
    def set_reference(self, wav_path: str, max_prompt_s: float = 6.0) -> None:
        if not os.path.isfile(wav_path):
            raise FileNotFoundError(f"Arquivo de referência não encontrado: {wav_path}")

        raw_audio, file_sr = sf.read(wav_path, dtype="float32", always_2d=False)
        cleaned_full = clean_full_reference(raw_audio, file_sr)
        if len(cleaned_full) < file_sr // 2:
            raise ValueError("Áudio de referência muito curto (use pelo menos 2 segundos de fala limpa).")

        # Cap super-embedding pool to 60s of clean speech
        full_for_emb = cleaned_full[: int(file_sr * 60.0)]
        full_t = torch.from_numpy(full_for_emb).to(self.device)
        full_16k = torchaudio.functional.resample(full_t, file_sr, 16000) if file_sr != 16000 else full_t

        # 1. Multi-segment averaged speaker identity (uses full harvested live!)
        self.style2 = self._compute_multi_segment_style(full_16k)

        # 2. Best clean passage for DiT mel prompt (supports up to 25s!)
        self.max_prompt_s = float(np.clip(max_prompt_s, 2.0, 25.0))
        prompt_np = pick_best_prompt_window(cleaned_full, file_sr, self.max_prompt_s)
        wave = torch.from_numpy(prompt_np).to(self.device)
        if file_sr != self.sr:
            wave = torchaudio.functional.resample(wave, file_sr, self.sr)

        ori_16k = self.resamp_model_to_16(wave)
        s_ori = self._semantic_fn(ori_16k.unsqueeze(0), floor_std=0.02)

        # 3. Extract target speaker's pitch contour & robust median F0 (Ultra 44kHz mode)
        f0_ori_tensor = None
        if self.f0_condition and self.f0_extractor is not None:
            f0_prompt = self.f0_extractor.infer_from_audio(ori_16k, thred=0.03)
            f0_ori_tensor = torch.from_numpy(f0_prompt).to(self.device)[None]

            # Compute robust median F0 over up to 20s of the reference track
            f0_med_audio = full_16k[: 16000 * 20]
            f0_full = self.f0_extractor.infer_from_audio(f0_med_audio, thred=0.03)
            voiced = f0_full[(f0_full > 55.0) & (f0_full < 550.0)]
            if voiced.size > 10:
                self.ref_median_log_f0 = float(np.median(np.log(voiced + 1e-5)))
                log(f"Tom médio da voz clonada: {np.exp(self.ref_median_log_f0):.0f} Hz")
            else:
                self.ref_median_log_f0 = None
            self.user_log_f0_ema = None

        self.mel2 = self._to_mel(wave.unsqueeze(0))
        target2_len = torch.LongTensor([self.mel2.size(2)]).to(self.device)
        self.prompt_condition = self.model.length_regulator(
            s_ori, ylens=target2_len, n_quantizers=3, f0=f0_ori_tensor
        )[0]
        self.reference_path = wav_path
        self._init_stream_buffers(self.block_time)

        if not self._warmed_up:
            dummy = np.full(int(BUS_SR * self.block_time), 0.04, dtype=np.float32)
            self.process_stream_chunk_48k(dummy)
            self._init_stream_buffers(self.block_time)
            self._warmed_up = True

        log(f"Voz pronta [{self.quality.upper()}]: {os.path.basename(wav_path)} (prompt {wave.numel()/self.sr:.1f}s)")

    def _compute_shifted_f0_stream(self, wav_16k_slice: torch.Tensor) -> torch.Tensor:
        """Extracts RMVPE F0 for the active window & smoothly maps user pitch to target speaker."""
        f0_np = self.f0_extractor.infer_from_audio(wav_16k_slice, thred=0.03)
        f0_t = torch.from_numpy(f0_np).to(self.device)[None]

        # Update running EMA of the user's natural speaking pitch (avoids erratic per-block pitch jumps!)
        voiced_np = f0_np[(f0_np > 55.0) & (f0_np < 500.0)]
        if voiced_np.size >= 8:
            cur_med = float(np.median(np.log(voiced_np + 1e-5)))
            if self.user_log_f0_ema is None:
                self.user_log_f0_ema = cur_med
            else:
                self.user_log_f0_ema = self.user_log_f0_ema * 0.85 + cur_med * 0.15

        voiced_mask = f0_t > 1.0
        log_f0 = torch.log(f0_t + 1e-5)
        shifted_log = log_f0.clone()

        if self.auto_f0_adjust and self.ref_median_log_f0 is not None and self.user_log_f0_ema is not None:
            # Clamp extreme auto-shifts to +/- 14 semitones so harmonics never break
            delta = float(np.clip(self.ref_median_log_f0 - self.user_log_f0_ema, -0.81, 0.81))
            shifted_log[voiced_mask] = log_f0[voiced_mask] + delta

        shifted = torch.where(voiced_mask, torch.exp(shifted_log), torch.zeros_like(f0_t))
        if abs(self.pitch_shift) > 0.05:
            factor = float(2.0 ** (np.clip(self.pitch_shift, -12.0, 12.0) / 12.0))
            shifted[voiced_mask] = shifted[voiced_mask] * factor
        return shifted

    @torch.inference_mode()
    def process_stream_chunk_48k(self, chunk_48k: np.ndarray) -> tuple[np.ndarray, float]:
        t0 = time.perf_counter()
        n_in = len(chunk_48k)
        if self.prompt_condition is None or n_in == 0:
            return chunk_48k.copy(), 0.0

        chunk_sec = n_in / float(BUS_SR)
        if abs(chunk_sec - self.block_time) > 0.015:
            self._init_stream_buffers(chunk_sec)

        clean_in = soft_limit(np.nan_to_num(chunk_48k, nan=0.0), knee=0.68, ceiling=0.88)

        n_20ms = n_in // 960
        if n_20ms > 0:
            sub_rms = np.sqrt(np.mean(clean_in[: n_20ms * 960].reshape(n_20ms, 960) ** 2, axis=1) + 1e-12)
            max_sub_rms = float(np.max(sub_rms))
        else:
            max_sub_rms = float(np.sqrt(np.mean(clean_in ** 2) + 1e-12))

        has_voice = max_sub_rms >= self.vad_threshold
        if has_voice:
            self._silent_blocks = 0
        else:
            self._silent_blocks += 1

        in_for_ai = clean_in if has_voice else (clean_in + self._rng.standard_normal(n_in).astype(np.float32) * 1.5e-4)
        in_t = torch.from_numpy(np.ascontiguousarray(in_for_ai)).to(self.device)
        in_16k = self.resamp_48_to_16(in_t)

        step_16k = min(in_16k.numel(), self.input_wav_res.numel())
        self.input_wav_res[:-step_16k] = self.input_wav_res[step_16k:].clone()
        self.input_wav_res[-step_16k:] = in_16k[:step_16k]

        # Generous hang-time (3 blocks ~ 2.4–2.7s) so mid-sentence pauses never get chopped!
        if self._silent_blocks > 3:
            self.sola_buffer.zero_()
            self._was_sleeping = True
            return np.zeros(n_in, dtype=np.float32), (time.perf_counter() - t0) * 1000.0

        # 2. Semantic + optional RMVPE F0 + DiT + BigVGAN-v2
        s_alt = self._semantic_fn(self.input_wav_res.unsqueeze(0), floor_std=0.045)
        ce_diff_frames = int((self.extra_time_ce - self.extra_time) * 50)
        if ce_diff_frames > 0 and ce_diff_frames < s_alt.size(1) - 6:
            s_alt = s_alt[:, ce_diff_frames:]
            f0_start_16k = ce_diff_frames * 320
        else:
            ce_diff_frames = 0
            f0_start_16k = 0

        f0_alt_tensor = None
        if self.f0_condition and self.f0_extractor is not None:
            f0_slice = self.input_wav_res[f0_start_16k:]
            f0_alt_tensor = self._compute_shifted_f0_stream(f0_slice)

        target_frames = int((self.skip_head + self.return_length + self.skip_tail - ce_diff_frames) / 50.0 * self.sr // self.hop_length)
        target_lengths = torch.LongTensor([max(8, target_frames)]).to(self.device)
        cond = self.model.length_regulator(s_alt, ylens=target_lengths, n_quantizers=3, f0=f0_alt_tensor)[0]
        cat_cond = torch.cat([self.prompt_condition, cond], dim=1)

        with torch.autocast(device_type=self.device.type, dtype=torch.float16 if self.fp16 else torch.float32):
            vc_mel = self.model.cfm.inference(
                cat_cond,
                torch.LongTensor([cat_cond.size(1)]).to(self.device),
                self.mel2,
                self.style2,
                None,
                n_timesteps=self.diffusion_steps,
                temperature=self.temperature,
                inference_cfg_rate=self.cfg_rate,
            )
            vc_mel = vc_mel[:, :, self.mel2.size(-1):]
            vc_wave = self.vocoder(vc_mel.float()).squeeze().float()

        out_len = self.return_length * self.sr // 50
        tail_len = self.skip_tail * self.sr // 50
        if vc_wave.numel() >= out_len + tail_len:
            infer_wav = vc_wave[-out_len - tail_len: -tail_len] if tail_len > 0 else vc_wave[-out_len:]
        else:
            infer_wav = F.pad(vc_wave, (0, max(0, out_len - vc_wave.numel())))[:out_len]

        # 3. SOLA phase-aligned overlap-add crossfade
        needed_sola = self.sola_buffer_frame + self.sola_search_frame
        if infer_wav.numel() >= needed_sola + self.block_frame:
            if float(self.sola_buffer.abs().max().item()) > 1e-4:
                conv_in = infer_wav[None, None, :needed_sola]
                cor_nom = F.conv1d(conv_in, self.sola_buffer[None, None, :])
                cor_den = torch.sqrt(
                    F.conv1d(conv_in ** 2, torch.ones(1, 1, self.sola_buffer_frame, device=self.device)) + 1e-8
                )
                score = cor_nom[0, 0] / cor_den[0, 0]
                sola_offset = int(torch.argmax(score, dim=0).item()) if score.numel() > 1 else 0
            else:
                sola_offset = 0
            infer_wav = infer_wav[sola_offset:]
            infer_wav[: self.sola_buffer_frame] = (
                infer_wav[: self.sola_buffer_frame] * self.fade_in + self.sola_buffer * self.fade_out
            )
            self.sola_buffer[:] = infer_wav[self.block_frame: self.block_frame + self.sola_buffer_frame]
            block_sr = infer_wav[: self.block_frame]
        else:
            block_sr = F.pad(infer_wav, (0, max(0, self.block_frame - infer_wav.numel())))[: self.block_frame]

        out_48k = self.resamp_model_to_48(block_sr).detach().cpu().numpy().astype(np.float32)
        if len(out_48k) < n_in:
            out_48k = np.pad(out_48k, (0, n_in - len(out_48k)))
        elif len(out_48k) > n_in:
            out_48k = out_48k[:n_in]

        # 4. Transparent studio post-chain (DC block + wake/sleep fades + soft limiter)
        out_48k, self._out_hpf_zi = sosfilt(self._out_hpf_sos, out_48k, zi=self._out_hpf_zi)
        out_48k = out_48k.astype(np.float32)

        if self._was_sleeping:
            ramp_n = min(int(0.022 * BUS_SR), n_in)
            out_48k[:ramp_n] *= np.sin(0.5 * np.pi * np.linspace(0.0, 1.0, ramp_n, dtype=np.float32)) ** 2
            self._was_sleeping = False
        elif self._silent_blocks == 3:
            ramp_n = min(int(0.035 * BUS_SR), n_in)
            out_48k[-ramp_n:] *= np.cos(0.5 * np.pi * np.linspace(0.0, 1.0, ramp_n, dtype=np.float32)) ** 2

        out_48k = soft_limit(out_48k, knee=0.72, ceiling=0.88)
        elapsed_ms = (time.perf_counter() - t0) * 1000.0
        return out_48k, elapsed_ms

    @torch.inference_mode()
    def offline_clone(
        self,
        source_path: str,
        ref_path: str,
        out_path: str,
        diffusion_steps: int = 25,
        cfg_rate: float = 0.7,
        max_prompt_s: float = 12.0,
    ) -> float:
        """Studio-quality offline voice conversion (supports arbitrarily long source clips!)."""
        t0 = time.perf_counter()
        if ref_path != self.reference_path or abs(max_prompt_s - self.max_prompt_s) > 0.5:
            self.set_reference(ref_path, max_prompt_s=max_prompt_s)

        src, src_sr = sf.read(source_path, dtype="float32", always_2d=False)
        if src.ndim > 1:
            src = src.mean(axis=1)
        src = soft_limit(np.nan_to_num(src, nan=0.0), knee=0.72, ceiling=0.90)
        src_t = torch.from_numpy(np.ascontiguousarray(src)).to(self.device)
        src_16k = torchaudio.functional.resample(src_t, src_sr, 16000) if src_sr != 16000 else src_t

        # Process in seamless 16s chunks with 0.5s crossfade so even multi-minute files work cleanly
        win_16k = 16000 * 16
        ov_16k = 16000 // 2
        step_16k = win_16k - ov_16k
        ov_out = int(0.5 * self.sr)
        out_parts: list[np.ndarray] = []

        for start in range(0, src_16k.numel(), step_16k):
            sub_16k = src_16k[start: start + win_16k]
            if sub_16k.numel() < 1600:
                continue
            s_alt = self._semantic_fn(sub_16k.unsqueeze(0), floor_std=0.025)
            f0_alt = self._compute_shifted_f0_stream(sub_16k) if (self.f0_condition and self.f0_extractor is not None) else None
            tlen = torch.LongTensor([max(8, int((sub_16k.numel() / 16000.0) * self.sr // self.hop_length))]).to(self.device)
            cond = self.model.length_regulator(s_alt, ylens=tlen, n_quantizers=3, f0=f0_alt)[0]
            cat_cond = torch.cat([self.prompt_condition, cond], dim=1)
            with torch.autocast(device_type=self.device.type, dtype=torch.float16 if self.fp16 else torch.float32):
                vc_mel = self.model.cfm.inference(
                    cat_cond,
                    torch.LongTensor([cat_cond.size(1)]).to(self.device),
                    self.mel2,
                    self.style2,
                    None,
                    n_timesteps=int(np.clip(diffusion_steps, 4, 50)),
                    temperature=self.temperature,
                    inference_cfg_rate=float(np.clip(cfg_rate, 0.0, 1.0)),
                )
                vc_mel = vc_mel[:, :, self.mel2.size(-1):]
                part = self.vocoder(vc_mel.float()).squeeze().float().detach().cpu().numpy()
            out_parts.append(part)
            if start + win_16k >= src_16k.numel():
                break

        if not out_parts:
            raise ValueError("Áudio de origem vazio.")

        # Overlap-add crossfade stitch
        merged = out_parts[0]
        for nxt in out_parts[1:]:
            ov = min(ov_out, len(merged) // 2, len(nxt) // 2)
            if ov > 16:
                fi = np.sin(0.5 * np.pi * np.linspace(0.0, 1.0, ov, dtype=np.float32)) ** 2
                fo = 1.0 - fi
                blended = merged[-ov:] * fo + nxt[:ov] * fi
                merged = np.concatenate([merged[:-ov], blended, nxt[ov:]])
            else:
                merged = np.concatenate([merged, nxt])

        merged_t = torch.from_numpy(merged).to(self.device)
        out_48k = self.resamp_model_to_48(merged_t).detach().cpu().numpy().astype(np.float32)
        try:
            b, a = butter(2, 65.0 / (0.5 * BUS_SR), btype="highpass")
            out_48k = filtfilt(b, a, out_48k).astype(np.float32)
        except Exception:
            pass
        fade = min(int(0.018 * BUS_SR), len(out_48k) // 10)
        if fade > 4:
            r = np.linspace(0.0, 1.0, fade, dtype=np.float32)
            out_48k[:fade] *= r
            out_48k[-fade:] *= r[::-1]
        out_48k = soft_limit(out_48k, knee=0.72, ceiling=0.90)

        os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
        sf.write(out_path, out_48k, BUS_SR, subtype="FLOAT")
        return time.perf_counter() - t0


def _start_parent_stdin_watchdog() -> None:
    """Exit cleanly if the parent BananaDesk process dies and closes our stdin pipe."""
    if sys.stdin is None or sys.stdin.isatty():
        return

    def _watch() -> None:
        try:
            while sys.stdin.read(64):
                pass
        except Exception:
            pass
        os._exit(0)

    threading.Thread(target=_watch, daemon=True, name="parent-watchdog").start()


def run_server(port: int, quality: str, fp16: bool) -> None:
    _start_parent_stdin_watchdog()
    engine = SeedVcEngine(quality=quality, fp16=fp16)

    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(("127.0.0.1", port))
    srv.listen(2)
    actual_port = srv.getsockname()[1]
    print(f"VOXDECK_AI_READY port={actual_port} gpu={engine.gpu_name} vram_mb={engine.vram_mb()}", flush=True)

    running = True
    while running:
        try:
            conn, _ = srv.accept()
            conn.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        except OSError:
            break

        with conn:
            while running:
                try:
                    header = recv_exact(conn, 5)
                    opcode, length = struct.unpack("<BI", header)
                    payload = recv_exact(conn, length) if length > 0 else b""
                except (EOFError, ConnectionResetError, OSError):
                    break

                try:
                    if opcode == OP_AUDIO_CHUNK:
                        chunk = np.frombuffer(payload, dtype=np.float32)
                        out, infer_ms = engine.process_stream_chunk_48k(chunk)
                        resp = struct.pack("<f", float(infer_ms)) + out.tobytes()
                        send_frame(conn, OP_AUDIO_CHUNK, resp)

                    elif opcode == OP_SET_REFERENCE:
                        req = json.loads(payload.decode("utf-8"))
                        engine.diffusion_steps = int(np.clip(req.get("diffusion_steps", engine.diffusion_steps), 2, 30))
                        engine.cfg_rate = float(np.clip(req.get("cfg_rate", engine.cfg_rate), 0.2, 0.85))
                        engine.auto_f0_adjust = bool(req.get("auto_f0", engine.auto_f0_adjust))
                        engine.pitch_shift = float(np.clip(req.get("pitch_shift", engine.pitch_shift), -12.0, 12.0))
                        if "block_time" in req:
                            engine._init_stream_buffers(float(req["block_time"]))
                        if "vad_db" in req:
                            vad_db = min(-50.0, float(req["vad_db"]))
                            engine.vad_threshold = 10.0 ** (vad_db / 20.0)
                        prompt_s = float(np.clip(req.get("max_prompt_s", engine.max_prompt_s), 2.0, 12.0))
                        engine.set_reference(req["path"], prompt_s)
                        resp = json.dumps({
                            "ok": True, "gpu": engine.gpu_name, "vram_mb": engine.vram_mb(),
                            "reference": engine.reference_path, "quality": engine.quality
                        }).encode("utf-8")
                        send_frame(conn, OP_SET_REFERENCE, resp)

                    elif opcode == OP_UPDATE_PARAMS:
                        req = json.loads(payload.decode("utf-8"))
                        if "diffusion_steps" in req:
                            engine.diffusion_steps = int(np.clip(req["diffusion_steps"], 2, 30))
                        if "cfg_rate" in req:
                            engine.cfg_rate = float(np.clip(req["cfg_rate"], 0.2, 0.85))
                        if "auto_f0" in req:
                            engine.auto_f0_adjust = bool(req["auto_f0"])
                        if "pitch_shift" in req:
                            engine.pitch_shift = float(np.clip(req["pitch_shift"], -12.0, 12.0))
                        if "vad_db" in req:
                            vad_db = min(-50.0, float(req["vad_db"]))
                            engine.vad_threshold = 10.0 ** (vad_db / 20.0)
                        if "block_time" in req:
                            engine._init_stream_buffers(float(req["block_time"]))
                        send_frame(conn, OP_UPDATE_PARAMS, b'{"ok":true}')

                    elif opcode == OP_OFFLINE_CLONE:
                        req = json.loads(payload.decode("utf-8"))
                        secs = engine.offline_clone(
                            req["source_path"],
                            req["ref_path"],
                            req["out_path"],
                            int(req.get("diffusion_steps", 25)),
                            float(req.get("cfg_rate", 0.7)),
                            float(req.get("max_prompt_s", 12.0)),
                        )
                        resp = json.dumps({"ok": True, "seconds": round(secs, 2), "out_path": req["out_path"]}).encode("utf-8")
                        send_frame(conn, OP_OFFLINE_CLONE, resp)

                    elif opcode == OP_PING_STATUS:
                        resp = json.dumps({
                            "ok": True, "ready": True, "gpu": engine.gpu_name,
                            "vram_mb": engine.vram_mb(), "reference": engine.reference_path,
                            "quality": engine.quality
                        }).encode("utf-8")
                        send_frame(conn, OP_PING_STATUS, resp)

                    elif opcode == OP_SHUTDOWN:
                        send_frame(conn, OP_SHUTDOWN, b'{"ok":true}')
                        running = False
                        break
                except Exception as exc:
                    err = json.dumps({"ok": False, "error": str(exc)}).encode("utf-8")
                    send_frame(conn, opcode, err)

    srv.close()
    log("Shutdown complete.")


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("--port", type=int, default=0)
    p.add_argument("--quality", type=str, default="ultra", choices=["ultra", "hd", "fast"])
    p.add_argument("--fp16", action="store_true", default=True)
    p.add_argument("--self-test", action="store_true")
    args = p.parse_args()

    if args.self_test:
        eng = SeedVcEngine(quality=args.quality, fp16=args.fp16)
        ref = os.path.join(SCRIPT_DIR, "voices", "pt_humberto.wav")
        if not os.path.isfile(ref):
            ref = os.path.join(SEED_VC_DIR, "examples", "reference", "trump_0.wav")
        eng.set_reference(ref, max_prompt_s=eng.max_prompt_s)

        n = int(BUS_SR * eng.block_time)
        t = np.linspace(0, eng.block_time, n, dtype=np.float32)
        speech = 0.25 * np.sin(2 * np.pi * 155 * t)
        for i in range(4):
            out, ms = eng.process_stream_chunk_48k(speech)
            log(f"{args.quality.upper()} STREAM run {i+1}: block={eng.block_time*1000:.0f}ms | infer={ms:.1f}ms ({eng.block_time*1000.0/max(ms,1.0):.2f}x RT) | peak={np.max(np.abs(out)):.3f} | VRAM={eng.vram_mb()} MB")
    else:
        run_server(args.port, args.quality, args.fp16)
