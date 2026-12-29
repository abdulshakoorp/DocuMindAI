# syntax=docker/dockerfile:1
# One image for both hosts. Build the worker with:  docker build --build-arg PROJECT=DocuMind.Worker --build-arg RUNTIME=runtime .
ARG RUNTIME=aspnet

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT=DocuMind.Web
WORKDIR /source

# Restore first, from project files only, so this layer is reused until a dependency changes.
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/DocuMind.Domain/DocuMind.Domain.csproj src/DocuMind.Domain/
COPY src/DocuMind.Application/DocuMind.Application.csproj src/DocuMind.Application/
COPY src/DocuMind.Infrastructure/DocuMind.Infrastructure.csproj src/DocuMind.Infrastructure/
COPY src/DocuMind.Web/DocuMind.Web.csproj src/DocuMind.Web/
COPY src/DocuMind.Worker/DocuMind.Worker.csproj src/DocuMind.Worker/
RUN dotnet restore src/${PROJECT}/${PROJECT}.csproj

COPY src/ src/
RUN dotnet publish src/${PROJECT}/${PROJECT}.csproj -c Release -o /app --no-restore

# Debian/Ubuntu based on purpose: the sqlite-vec extension is built against glibc, so Alpine images will not load it.
FROM mcr.microsoft.com/dotnet/${RUNTIME}:10.0 AS final
ARG PROJECT=DocuMind.Web
WORKDIR /app
COPY --from=build /app ./

# All state lives in one folder: SQLite database, uploaded files, encryption keys and logs. Mount a volume here.
RUN mkdir /data && chown $APP_UID /data
VOLUME /data
ENV Storage__RootPath=/data \
    Database__Provider=Sqlite \
    ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=0 \
    APP_DLL=${PROJECT}.dll
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["sh", "-c", "exec dotnet \"$APP_DLL\" \"$@\"", "--"]
