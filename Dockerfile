# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/Fatorgi.Api/Fatorgi.Api.csproj src/Fatorgi.Api/
RUN dotnet restore src/Fatorgi.Api/Fatorgi.Api.csproj
COPY src/ src/
RUN dotnet publish src/Fatorgi.Api/Fatorgi.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# The non-root user the base image ships with.
USER $APP_UID
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Fatorgi.Api.dll"]
