# OrcaHello SRKW Inference System

Southern Resident Killer Whale call detection model and live inference orchestrator (together called the "Inference System").

Clone this repository recursively to include the `orca-hls-utils` submodule before following the setup instructions:

```bash
git clone --recurse-submodules https://github.com/orcasound/orcahello.git
```

## Quick Start: Standalone SRKW Detector Model

**Model on HuggingFace**: [orcasound/orcahello-srkw-detector-v1](https://huggingface.co/orcasound/orcahello-srkw-detector-v1)

Prerequisites:
- python 3.11 with [uv installed](https://docs.astral.sh/uv/getting-started/installation/#installation-methods)
- appropriate `uv venv` [environment created](https://docs.astral.sh/uv/pip/environments/) and activated

```bash
cd InferenceSystem
uv sync
```

```python
from orcahello_inference.model import OrcaHelloSRKWDetectorV1

model = OrcaHelloSRKWDetectorV1.from_pretrained("orcasound/orcahello-srkw-detector-v1")
result = model.detect_srkw_from_file("audio.wav")

print(f"Orca detected: {result.global_prediction}")
print(f"Confidence: {result.global_confidence:.2f}")
```

For more details see [MODEL_CARD.md](model/MODEL_CARD.md) for usage, and [DEVELOPMENT.md](DEVELOPMENT.md#model-inference) for development & convenience scripts.

## Use from Another Python Project

Another uv project can reuse the detector's audio preprocessing and keep its own `src/` directory. Point a path dependency at a recursive clone of this repository:

```toml
[project]
name = "dataset-toolkit"
version = "0.1.0"
requires-python = ">=3.11"
dependencies = ["aifororcas-inference-v1"]

[tool.uv.sources]
aifororcas-inference-v1 = { path = "../orcahello/InferenceSystem" }
```

```python
from orcahello_inference.model.audio_frontend import load_processed_waveform
from orcahello_inference.model.types import DetectorInferenceConfig

config = DetectorInferenceConfig.from_yaml("../orcahello/InferenceSystem/model/config.yaml")
waveform, sample_rate = load_processed_waveform("audio.wav", config.as_dict()["audio"])
```

- Load `model/config.yaml` from the checkout to match the detector's preprocessing. It is not part of the installed package, and `DetectorInferenceConfig()` has different normalization and window defaults.
- uv may keep the installed copy after source edits. Refresh it with `uv sync --reinstall-package aifororcas-inference-v1`.
- Only the core dependencies are installed. The API and orchestrator need the dependency groups in this project's `pyproject.toml`, so run them from the checkout.

### Migrating from `src`

The code moved from `src/` to the `orcahello_inference` package. The old paths have no forwarding module. Run the new commands from `InferenceSystem/`.

| Before | After |
| --- | --- |
| `from src.model import ...` | `from orcahello_inference.model import ...` |
| `python src/LiveInferenceOrchestrator.py` | `python -m orcahello_inference.LiveInferenceOrchestrator` |
| `uvicorn api.app:create_app --factory --app-dir src` | `uvicorn orcahello_inference.api.app:create_app --factory` |

## Quick Start: Audio Analysis API

The on-demand FastAPI service analyzes uploaded WAV/FLAC audio independently from the live streaming pipeline. See [docs/api.md](docs/api.md) for configuration, local and Docker startup, and request examples.

## Quick Start: Live Inference Orchestrator

The inference orchestrator streams audio from Orcasound's S3 buckets through the `orca-hls-utils` submodule, runs AI inference on audio clips, and uploads positive detections to the OrcaHello Azure backend (Blob Storage, CosmosDB). Entry point: [orcahello_inference/LiveInferenceOrchestrator.py](orcahello_inference/LiveInferenceOrchestrator.py).

```bash
cd InferenceSystem
uv sync --group prod
```

The model is downloaded automatically from HuggingFace Hub on first use.

```bash
uv run python -m orcahello_inference.LiveInferenceOrchestrator \
  --orch_config tests/orch_configs/LiveHLS/LiveHLS_OrcasoundLab.yml \
  --max_live_iterations 2
```

Since this is a test meant to run locally, `upload_to_azure` within `orch_config` is set to `false` and no updates are made to the backend (Azure Blob Storage, CosmosDB). See [tests/orch_configs](tests/orch_configs) for more config examples.

```
2026-03-20 15:38:00,012 INFO --- [iter 0] LiveHLS poll: fetching segments in [1774046160, 1774046220] (now=1774046280, delay=60.0s)
2026-03-20 15:38:02,144 INFO Processing clip: rpi-orcasound-lab_2026_03_20_15_36_00.wav, start_timestamp=2026-03-20T22:36:00Z
.../.venv/lib/python3.11/site-packages/torchaudio/functional/functional.py:582: UserWarning: At least one mel filterbank has all zero values. The value for `n_mels` (256) may be set too high. Or, the value for `n_freqs` (1281) may be set too low.
  warnings.warn(

=== Performance ===
File duration:   59.00s
Processing time: 0.30s
Realtime factor: 196.25x

=== Summary ===
1/29 segments predicted positive
Detected at times: [14.0]
global_confidence: 0.491
global_prediction: 0
2026-03-20 15:38:02,964 INFO Inference: prediction=0, confidence=0.491, positive_segments=1/29
2026-03-20 15:38:02,964 DEBUG Deleted local files: wav_dir/rpi-orcasound-lab_2026_03_20_15_36_00.wav
2026-03-20 15:38:02,964 INFO [iter 0] LiveHLS poll: got 1 clips
2026-03-20 15:38:02,964 DEBUG Sleeping for 57.0s until 1774046340
```

## Releasing the live inference system

Run [InferenceSystem-deploy](../.github/workflows/InferenceSystem-deploy.yaml) manually. Select a branch or tag in **Use workflow from** (normally `main`), enter an unused release version such as `v2.2.0`, and check every hydrophone location you want to deploy. The build uses the exact commit selected for the run; no separate source argument is needed. The workflow publishes the image and records its immutable digest, then waits for approval before deploying that same image to all selected locations in the same run.

A repository administrator must first configure required reviewers on the **inference-production** environment. Without that protection rule, the deployment job will not pause. After publishing, review the image summary and select **Review deployments > Approve and deploy**. You do not need to copy a publish run ID.

Deployment applies the namespace's ConfigMap and full deployment manifest, stops the old pods, and starts the published image. Failures attempt to restore the saved configuration and deployment. Verify pod health, logs, and the [Orcanode monitor](https://orcanodemonitor.azurewebsites.net/OrcaHelloOverview), then update each selected namespace's repository manifest to match the deployed image digest.

ConfigMap changes pushed to `main` automatically start **InferenceSystem-deploy-configmaps**. It applies the ConfigMaps changed in the latest commit and restarts their existing images without an approval step. A manual run applies all ConfigMaps. Image and ConfigMap deployments share one global lock and run sequentially.

See [DEVELOPMENT.md](DEVELOPMENT.md#deployment) for environment setup, release instructions, and the manual fallback, and [AzurePlaybook.md](AzurePlaybook.md) for troubleshooting.

## Development

For local scripts, testing, Docker, deployment, and contributing: [DEVELOPMENT.md](DEVELOPMENT.md)
