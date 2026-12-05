FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ProtocolLab.sln ./
COPY src/ProtocolLab.Api/ProtocolLab.Api.csproj src/ProtocolLab.Api/
RUN dotnet restore src/ProtocolLab.Api/ProtocolLab.Api.csproj
COPY . .
RUN dotnet publish src/ProtocolLab.Api/ProtocolLab.Api.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
ENV ASPNETCORE_URLS=http://0.0.0.0:8080
ENV PROTOCOLLAB_URL=http://0.0.0.0:8080
COPY --from=build /app/publish .
EXPOSE 8080
ENTRYPOINT ["dotnet", "ProtocolLab.Api.dll"]
