#pragma once
#include <d3d11.h>
#include <dxgi1_2.h>

namespace screenshot {
HRESULT CopyTexture(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Texture2D* source,
    RECT monitor, DXGI_MODE_ROTATION rotation, RECT intersection, Frame destination, HANDLE cancelEvent);
}
