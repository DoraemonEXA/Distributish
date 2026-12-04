FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Distributish/Distributish.csproj ./
RUN dotnet restore Distributish.csproj
COPY Distributish/ ./
RUN dotnet publish Distributish.csproj -c Release --no-restore -o /publish -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /publish/ ./
ENV Distributish__DataRoot=/data \
    Distributish__SigningKeyPath=/data/secrets/release-private.pem
RUN install -d -m 0700 -o app -g app /data
USER $APP_UID
EXPOSE 8080
CMD ["sh", "-c", "exec dotnet Distributish.dll --http_ports \"${PORT:-8080}\""]
