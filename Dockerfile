FROM node:22-bookworm-slim AS web
WORKDIR /source/src/Application/Web
COPY src/Application/Web/package.json src/Application/Web/package-lock.json ./
RUN npm ci
COPY src/Application/Web/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS publish
WORKDIR /source
COPY src/Sdk/Core/MinGo.Agents.Core.csproj src/Sdk/Core/
COPY src/Sdk/Harness/MinGo.Agents.Harness.csproj src/Sdk/Harness/
COPY src/Sdk/Providers/MinGo.Agents.Providers.csproj src/Sdk/Providers/
COPY src/Sdk/Tools/MinGo.Agents.Tools.csproj src/Sdk/Tools/
COPY src/Application/Server/MinGo.Agents.Server.csproj src/Application/Server/
RUN dotnet restore src/Application/Server/MinGo.Agents.Server.csproj
COPY src/Sdk/ src/Sdk/
COPY src/Application/Server/ src/Application/Server/
COPY --from=web /source/src/Application/Web/dist/ src/Application/Web/dist/
RUN dotnet publish src/Application/Server/MinGo.Agents.Server.csproj -c Release --no-restore -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=publish /out/ ./
RUN mkdir -p /app/data && chown "$APP_UID" /app/data
ENV ASPNETCORE_URLS=http://+:8080 \
    HOME=/app/data
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "MinGo.Agents.Server.dll"]
