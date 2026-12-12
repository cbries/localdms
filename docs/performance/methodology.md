# Performance Methodology

No public LocalDMS benchmark result is currently certified. This document defines the required method for future
measurements.

## Required metadata

Record:

- git commit and date;
- OS and architecture;
- Docker/Compose versions;
- CPU, RAM, GPU, VRAM and storage type;
- PostgreSQL, worker, and web versions;
- Ollama version and exact model tags/digests;
- quantization;
- document count, page count, file types, and scan quality;
- concurrency settings;
- P50/P95/P99 where latency distributions are meaningful.

## Synthetic workloads

Use generated documents only. Cover text PDFs, scans, poor scans, rotated pages, Office files, email, and multilingual
content. Keep a ground-truth JSON or CSV outside private archives.

## Suggested metrics

- documents imported per minute;
- OCR pages per minute;
- AI classifications per minute;
- embedding generation per minute;
- search P50/P95/P99 latency;
- queue depth and recovery time;
- CPU, RAM, GPU, VRAM, database, and temporary-storage use.

Do not report target-size scenarios as measured results until a runnable benchmark and repeatable data set exist.
