# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props .editorconfig ./
COPY src/MirrorBox.Core/ src/MirrorBox.Core/
COPY src/MirrorBox.Cli/ src/MirrorBox.Cli/
RUN dotnet publish src/MirrorBox.Cli/MirrorBox.Cli.csproj -c Release -o /app /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/runtime:8.0
WORKDIR /data
COPY --from=build /app /app
USER app
ENTRYPOINT ["dotnet", "/app/mirrorbox.dll"]
