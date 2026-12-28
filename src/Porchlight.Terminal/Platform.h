#pragma once
#include "Graphics.h"
#include <d3d11.h>

ComPtr<ID3D11Device> createDevice(D3D_DRIVER_TYPE type);
HRESULT deviceRemovedReason(ID3D11Device* device);
ComPtr<IDWriteRenderingParams> textPreferences(IDWriteFactory* factory);
