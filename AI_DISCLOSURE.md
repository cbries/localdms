# AI Disclosure

## Development-time AI use

The original implementation of LocalDMS was created with substantial assistance from GitHub Copilot and AI coding
agents using Fusion. The author estimates that approximately 99% of the implementation was AI-generated. This estimate
is not based on automated authorship measurement and does not represent a quality or test-coverage percentage.

Human responsibility covered:

- problem definition and requirements;
- architecture and technology decisions;
- prompting and agent direction;
- integration and infrastructure setup;
- review, correction, and practical testing;
- project direction and release decisions.

AI-generated code requires independent review. Defects, incomplete implementations, unsafe assumptions, and
hallucinated dependencies or configuration remain possible.

## Runtime AI use

LocalDMS can use an Ollama-compatible inference endpoint for classification, metadata suggestions, embeddings, and
document assistance. Ollama may run locally, in Docker, or on a trusted machine on the network. Runtime document
processing is not a cloud service unless the user explicitly configures a remote endpoint.

The application also works for import, OCR, full-text search, and fuzzy search without an available AI model.

## Risks and safeguards

- AI responses are evidence-checked by application code where possible.
- Suggested metadata is not treated as authoritative until manually reviewed.
- Model output may hallucinate values, misclassify documents, or misunderstand context.
- Embedding model changes require re-indexing and possible data migration.
- OCR quality depends on scan quality and document language.
- Human review and correction remain necessary.

## Contributions

Contributors must understand and disclose material AI assistance when it affects the provenance or review scope of a
change. Contributions must still meet repository tests, privacy rules, synthetic-data requirements, and maintainers'
review. AI tools must not be used to add unverified secrets, fabricated tests, or unreviewed dependencies.
