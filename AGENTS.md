# Repository Guidelines

## Project Structure

`Distributish.slnx` contains one .NET 10 Blazor web project. Keep deployable features in `Distributish/`. Use `Program.cs` for service registration and HTTP middleware. Under `Components/`, put routable pages in `Pages/` and shared layouts in `Layout/`. `App.razor` loads app-wide assets, and `Routes.razor` selects the page and its default layout.

Keep bundled static assets in `Distributish/wwwroot/` and component-specific CSS and JavaScript beside the component (`ReconnectModal.razor.js`, for example).

## Implementing the MVP

Use [README.md](README.md) for architecture decisions and [MVP.md](MVP.md) for the current milestone and its acceptance cases.

- Share release and version-selection logic between Blazor pages and Minimal API handlers. Keep large transfers on HTTP endpoints.
- Store metadata in SQLite and file bytes under the configured persistent data root. Use server-generated storage keys. Make completed files durable before committing their release references.
- Check publication state on every public read, including direct downloads. Preserve the bytes at every published artifact URL.
- Accept patches produced by build tools. Match their source, target and format, and include the corresponding full artifact in the signed manifest.

## Build and Run

Run these commands from the repository root with the .NET 10 SDK installed.

- `dotnet build Distributish.slnx` restores dependencies and compiles the solution.
- `dotnet run --project Distributish --launch-profile http` starts the development server at `http://localhost:5126`.
- `dotnet watch --project Distributish` starts the app with hot reload while you edit Razor components and styles.

## Coding Style and Naming

Indent C# and nested Razor markup with four spaces. Use PascalCase for components and types, and camelCase for local variables. Match a component's filename to its name, as in `MainLayout.razor`. Nullable reference types and implicit usings are enabled. Follow the surrounding file's formatting when editing existing code.

## Testing

The template has no test project yet. Add integration tests alongside the first management API, using a temporary SQLite database and file directory. Run `dotnet test Distributish.slnx` and confirm tests were discovered. For UI changes, open the affected route. For routing changes, also visit an unknown URL and verify the “Not Found” page appears.