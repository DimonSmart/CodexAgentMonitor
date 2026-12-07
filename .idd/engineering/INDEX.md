# Engineering Rules Index

This index is a compact discovery projection for current Engineering Rules. Full rule documents are normative.

The `Rule` column contains stable `ENG-NNNN` identifiers only. Resolve each ID to exactly one current `.idd/engineering/ENG-NNNN.rule-*.md` file.

Next ID: ENG-0007

| Rule | Applicability | Applies when | Summary |
| --- | --- | --- | --- |
| ENG-0001 | Always | Любые изменения реализации | .NET 10, модульный монолит, границы модулей и Serilog |
| ENG-0002 | Conditional | Сбор и адаптация телеметрии | Общий интерфейс источников, наблюдение за файлами и обработка событий |
| ENG-0003 | Conditional | Хранение и индексирование | Локальная SQLite с WAL, Dapper, транзакции, миграции и индексы |
| ENG-0004 | Conditional | Веб-интерфейс и доставка обновлений | ASP.NET Core, Blazor Interactive Server, MudBlazor, SignalR и JS Interop |
| ENG-0005 | Conditional | Отрисовка Timeline и Events | SVG, виртуализация и отрисовка по видимой области |
| ENG-0006 | Conditional | Автоматические тесты | xUnit и Playwright |
