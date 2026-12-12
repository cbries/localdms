# Hardware Compatibility

The following classifications are based on implementation evidence and repository configuration. They are not vendor
certifications.

| Platform | Classification | Evidence |
|---|---|---|
| Linux x86-64, Docker Engine, CPU-only | Supported by implementation | Docker Compose and CPU worker configuration |
| Linux x86-64, NVIDIA GPU for Ollama | Implemented; not release-tested | `docker-compose.gpu.yml` and GPU monitoring override |
| AMD GPU / ROCm | Not verified | No dedicated compose path or test evidence |
| Intel GPU | Not verified | No dedicated compose path or test evidence |
| Apple Silicon | Expected to work for application containers, not tested | Ollama/container support is external to this repository |
| Windows x86-64 with Docker Desktop/WSL2 | Expected to work; not release-tested | No Windows clean-install evidence |
| macOS, Docker Desktop | Expected to work; not release-tested | No macOS clean-install evidence |
| ARM64 NAS | Partially implemented; not release-tested | Dockerfiles use architecture-dependent .NET base images |
| Remote Ollama | Implemented; no compatibility matrix | HTTP URL is configurable |

## Engineering estimates

These estimates require hardware-specific validation:

| Profile | CPU/RAM | Storage | AI |
|---|---:|---:|---|
| Minimum | 4 cores / 8 GB RAM | 50 GB SSD plus archive capacity | CPU inference or no Ollama |
| Recommended | 6+ cores / 16 GB RAM | SSD/NVMe for database and temp data | 3B model or remote Ollama |
| GPU-assisted | 6+ cores / 32 GB RAM | NVMe plus archive storage | NVIDIA GPU with at least 8 GB VRAM |
| Large archive | 8+ cores / 32 GB RAM or more | High-capacity SSD/NAS plus separate backup | Remote or GPU Ollama |

GPU acceleration applies primarily to Ollama inference. OCRmyPDF/Tesseract/PDF extraction and LibreOffice are not
documented here as GPU-accelerated. CPU fallback depends on the Ollama model server configuration.
