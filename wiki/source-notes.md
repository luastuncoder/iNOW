# Source notes

## Karpathy's LLM Wiki pattern

- Source: [LLM Wiki gist](https://gist.github.com/karpathy/442a6bf555914893e9891c11519de94f) (read 2026-12-20).
- Core pattern: preserve raw sources separately, maintain a structured persistent Markdown knowledge layer, and define its schema/workflows explicitly.
- Operations emphasized: ingest sources into existing topic pages, query/index before answering, file useful answers back into the wiki, and periodically lint for contradictions, stale claims, orphan pages, and missing references.
- Navigation roles: `index.md` is a content catalog; `log.md` is an append-only chronology.
- Applied here as a small repository wiki under `wiki/`; no external CLI or vector database is needed at this scale.
