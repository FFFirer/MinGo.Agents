FROM node:22-bookworm-slim AS web
WORKDIR /source/src/Web
COPY src/Web/package.json src/Web/package-lock.json ./
RUN npm ci
COPY src/Web/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS publish
WORKDIR /source
COPY src/Core/MinGo.Agents.Core.csproj src/Core/
COPY src/Harness/MinGo.Agents.Harness.csproj src/Harness/
COPY src/ModelAdapters/MinGo.Agents.ModelAdapters.csproj src/ModelAdapters/
COPY src/Server/MinGo.Agents.Server.csproj src/Server/
RUN dotnet restore src/Server/MinGo.Agents.Server.csproj
COPY src/Core/ src/Core/
COPY src/Harness/ src/Harness/
COPY src/ModelAdapters/ src/ModelAdapters/
COPY src/Server/ src/Server/
COPY --from=web /source/src/Web/dist/ src/Web/dist/
RUN dotnet publish src/Server/MinGo.Agents.Server.csproj -c Release --no-restore -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=publish /out/ ./
RUN mkdir -p /app/data && chown "$APP_UID" /app/data
ENV ASPNETCORE_URLS=http://+:8080 \
    HOME=/app/data
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "MinGo.Agents.Server.dll"]
