using System;
using _Game.PlayerSystem;
using FishNet.Connection;
using FishNet.Object;
using FishNet.Object.Synchronizing;
using Game.PopupSystem;
using Game.Utils;
using Steamworks;
using TMPro;
using UnityEngine;
using UnityEngine.Serialization;
using UnityEngine.TextCore.Text;

namespace Game.PlayerSystem
{
    public struct PlayerInfoData
    {
        public string Username;
        public ulong SteamID;

        public PlayerInfoData(string username, ulong steamID)
        {
            Username = username;
            SteamID = steamID;
        }
    }

    public class MyClient : BaseNetworkBehaviour
    {
        public static Action<MyClient> OnStartClient;
        public static Action<bool> OnIsReady;
        public static Action<MyClient> C_OnSetPosition;
        
        
        public readonly SyncVar<PlayerInfoData> PlayerInfo = new SyncVar<PlayerInfoData>();
        public readonly SyncVar<bool> IsReady = new SyncVar<bool>();

        [FormerlySerializedAs("mesh")]
        [Header("Controller")] 
        [SerializeField] private GameObject contoller;
        [SerializeField] private Behaviour[] componentsToEnable;
        
        //got lazy so decided to have the UI in the party a worldspace Canvas
        [Header("Party NameTag")] 
        [SerializeField] private TMP_Text _usernameText;
        [SerializeField] private TMP_Text _isReadyText;

        private PlayerMovement _movement;

        protected override void RegisterEvents()
        {
            PlayerConnectionManager.Instance.AllClients.Add(this);
            PlayerInfo.OnChange += OnPlayerDataChange;
            IsReady.OnChange += OnIsReadyChange;

            //if owned by/is local player
            if (IsOwner)
            {
                OnStartClient?.Invoke(this);
                PopupManager.Popup_Close();
            }
            
            Cmd_UpdatePlayerInfo(SteamClient.SteamId, SteamClient.Name);

        }
        
        protected override void UnregisterEvents()
        {
            PlayerConnectionManager.Instance.AllClients.Remove(this);
            
            OnStartClient?.Invoke(null);
            PlayerInfo.OnChange -= OnPlayerDataChange;
            IsReady.OnChange -= OnIsReadyChange;
        }

        [ObserversRpc]
        public void Rpc_ToggleController(bool value)
        {
            
            if(!IsOwner) return;

            Cursor.lockState = CursorLockMode.Locked;
            
            contoller.SetActive(value);

            foreach (var component in componentsToEnable)
            {
                component.enabled = value;
            }
        }

        [Server]
        public void S_SetPosition(Vector3 pos, Quaternion rot, bool toggleController)
        {
            //The server is the authority over the position, it teleports first.
            GetMovement().Teleport(pos, rot);

            //The owner resets its prediction too, otherwise it would replay old inputs from the new position.
            TRpc_SetPosition(Owner, pos, rot);
            Debug.Log("2");

            if (toggleController)
                Rpc_ToggleController(true);
        }

        [TargetRpc]
        private void TRpc_SetPosition(NetworkConnection conn, Vector3 pos, Quaternion rot)
        {
            GetMovement().Teleport(pos, rot);

            C_OnSetPosition?.Invoke(this);
        }

        private PlayerMovement GetMovement()
        {
            if (_movement == null)
                _movement = GetComponent<PlayerMovement>();
            return _movement;
        }

        #region SyncVar Hooks

        private void OnPlayerDataChange(PlayerInfoData prev, PlayerInfoData currentData, bool asserver)
        {
            _usernameText.text = currentData.Username;
        }

        //Trusting client with this data since its a coop game
        [ServerRpc]
        private void Cmd_UpdatePlayerInfo(ulong steamId, string username)
        {
            PlayerInfo.Value = new PlayerInfoData(username, steamId);
        }
        
        
        private void OnIsReadyChange(bool prev, bool value, bool asserver)
        {
            _isReadyText.text = value ? "Ready" : "Not Ready";
            
            if (IsOwner)
            {
                OnIsReady?.Invoke(value);
            }
        }
        
        [ServerRpc(RequireOwnership = false)]
        public void Cmd_ReadyUp()
        {
            IsReady.Value = !IsReady.Value;
        }

#endregion
   
    }
}