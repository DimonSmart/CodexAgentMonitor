# IDD Intent Index

This index helps humans and Coding Agents find relevant current intent documents.
It is not the source of truth.

Current `IDD-NNNN` documents directly under `.idd/intent/` contain normative
product intent, ADRs, or active spikes.

`GLOSSARY.md`, when present, is an optional unnumbered vocabulary support file
and is not listed in this index.

Git history is the source for deleted or previous document versions.

For shared or cross-cutting product intent, use `Area`, `Notes`, or equivalent
discovery metadata to make the scope obvious to planners. Existing projects do
not need a schema migration; keep their current INDEX shape when it already
communicates this information.

Implementation-only durable constraints belong in the optional
`.idd/engineering/` layer, not in this index.

## Current documents

The `Document` column contains stable `IDD-NNNN` identifiers only. Do not put
filenames, file paths, or Markdown links in this column. Resolve an identifier to
the unique current `.idd/intent/IDD-NNNN.*.md` file when the document must be
opened.

| Document | Role | Area | Notes |
| --- | --- | --- | --- |
| IDD-0001 | spec | Границы продукта | Пассивный мониторинг, платформы, безопасность и конфиденциальность |
| IDD-0002 | spec | Телеметрия и история | Журналы Codex, возобновление чтения, локальный индекс |
| IDD-0003 | spec | Модель исполнения | Проекты и worktree, сессии, дерево агентов, операции и достоверность |
| IDD-0004 | spec | Рабочая область | Макет, навигация, обзор проектов, настройки и живые обновления |
| IDD-0005 | spec | Timeline | Иерархия, временная шкала, фильтры, параллельность и Follow Live |
| IDD-0006 | spec | Inspector и Events | Детали агентов, инструментов, файлов, взаимодействий и событий |
| IDD-0007 | spec | Statistics | Метрики времени, параллельности, токенов и аномалий |
| IDD-0008 | spec | Simulation Mode | Сценарии, управление воспроизведением и изоляция данных |
| IDD-0009 | spike | Совместимость с Codex | Матрица телеметрии CLI и Desktop, Rollout Trace и App Server |
