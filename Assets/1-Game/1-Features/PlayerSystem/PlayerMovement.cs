using FishNet.Managing.Timing;
using FishNet.Object;
using FishNet.Object.Prediction;
using FishNet.Transporting;
using Game.InputSystem;
using Game.Utils;
using UnityEngine;

namespace _Game.PlayerSystem
{
    /// <summary>
    /// Server-authoritative movement with client-side prediction (FishNet 4.3.x Replicate/Reconcile).
    ///
    /// - The owner sends INPUT only (move dir, sprint, jump, yaw, pitch), never a position.
    /// - The server runs the very same movement code and is the only source of truth for the position.
    /// - The owner predicts locally and gets reconciled with the server state every tick.
    /// - Other players are synchronized by the (server authoritative) NetworkTransform, their
    ///   CharacterControllers stay enabled on every machine, so the movement of every player
    ///   (predicted on the client, authoritative on the server) collides with all other players.
    /// </summary>
    public class PlayerMovement : BaseNetworkBehaviour
    {
        #region Prediction data

        public struct MoveData : IReplicateData
        {
            public Vector2 Move;
            public bool Sprint;
            public bool Jump;
            //Absolute angles in degrees, so a lost / repeated input can never desync the look direction.
            public float Yaw;
            public float Pitch;

            private uint _tick;
            public void Dispose() { }
            public uint GetTick() => _tick;
            public void SetTick(uint value) => _tick = value;
        }

        public struct ReconcileData : IReconcileData
        {
            public Vector3 Position;
            public float Yaw;
            public float VerticalVelocity;

            private uint _tick;
            public void Dispose() { }
            public uint GetTick() => _tick;
            public void SetTick(uint value) => _tick = value;
        }

        #endregion

        [Header("Movement Settings")]
        [SerializeField] private float walkingSpeed = 7.5f;
        [SerializeField] private float runningSpeed = 11.5f;
        [SerializeField] private float jumpHeight = 8.0f;
        [SerializeField] private float gravity = 20.0f;
        public Camera playerCamera;

        [Header("Grounding")]
        [SerializeField] private LayerMask groundMask;
        [SerializeField] private Transform groundedCheck;
        [SerializeField] private float groundedDistance = 2;

        [Header("Camera")]
        [SerializeField] private Transform cameraHolder;
        [SerializeField] private float lookSpeed = 2.0f;
        [SerializeField] private float lookXLimit = 45.0f;

        public bool isGrounded;

        public CharacterController characterController
        {
            get
            {
                if (_characterController == null)
                    _characterController = GetComponent<CharacterController>();
                return _characterController;
            }
        }

        private CharacterController _characterController;

        //Simulation state (restored by reconcile).
        private float _verticalVelocity;

        //Local look state, owner only. Applied to the camera every frame, sent to the server every tick.
        private float _yaw;
        private float _pitch;

        //Jump is a single frame event but input is sampled once per tick, so it has to be latched.
        private bool _jumpQueued;

        //When the server has no input for a tick FishNet runs Move() with default data (state is Future).
        //Default data would mean yaw 0, so the last real input is reused for a short time instead.
        private const int MAX_PREDICTED_TICKS = 10;
        private MoveData _lastCreatedMove;
        private int _predictedTicks;

        //Owner camera smoothing. The simulation (CharacterController) only moves once per tick,
        //so the camera is interpolated between the positions of the last two ticks every frame.
        //The FishNet graphical object smoother is not used for the camera: it re-targets every tick
        //and makes the picture stutter while the rotation (mouse) is applied instantly.
        private Vector3 _prevTickPosition;
        private Vector3 _currTickPosition;
        private Vector3 _cameraLocalOffset = new Vector3(0f, 1.75f, 0f);

        //Ground check origin relative to the root. The simulation must not read child transforms,
        //because the graphical object (parent of groundedCheck) is smoothed by FishNet.
        private Vector3 _groundedLocalOffset = new Vector3(0f, 0.42f, 0f);

        #region Network lifecycle

        public override void OnStartNetwork()
        {
            base.OnStartNetwork();

            if (groundedCheck != null)
                _groundedLocalOffset = transform.InverseTransformPoint(groundedCheck.position);

            _yaw = transform.eulerAngles.y;
            _pitch = 0f;
            _verticalVelocity = 0f;
            _lastCreatedMove = new MoveData { Yaw = _yaw };
            _predictedTicks = 0;

            if (cameraHolder != null)
                _cameraLocalOffset = transform.InverseTransformPoint(cameraHolder.position);
            _prevTickPosition = _currTickPosition = transform.position;

            //Not tied to enabled: the server has to simulate players whose component is disabled.
            TimeManager.OnTick += TimeManager_OnTick;
            TimeManager.OnPostTick += TimeManager_OnPostTick;
        }

        public override void OnStopNetwork()
        {
            base.OnStopNetwork();

            if (TimeManager != null)
            {
                TimeManager.OnTick -= TimeManager_OnTick;
                TimeManager.OnPostTick -= TimeManager_OnPostTick;
            }
        }

        protected override void RegisterEvents()
        {
            if (IsOwner)
                InputManager.ProcessOnJump += OnJumpPressed;
        }

        protected override void UnregisterEvents()
        {
            InputManager.ProcessOnJump -= OnJumpPressed;
        }

        private void OnJumpPressed(bool _)
        {
            //enabled == controller is active (see MyClient.Rpc_ToggleController).
            if (enabled)
                _jumpQueued = true;
        }

        #endregion

        #region Tick

        private void TimeManager_OnTick()
        {
            //Runs on server, owner and spectators. FishNet decides what actually executes.
            Move(BuildMoveData());
        }

        private void TimeManager_OnPostTick()
        {
            //Owner: remember where the simulation ended up this tick (after reconcile + replay + Move).
            if (IsOwner)
            {
                _prevTickPosition = _currTickPosition;
                _currTickPosition = transform.position;
            }

            //Only does something on the server, it sends the authoritative state to the owner.
            CreateReconcile();
        }

        private MoveData BuildMoveData()
        {
            if (!IsOwner)
                return default;

            //Always send the current look angles, also while the controller is disabled
            //(lobby), otherwise the server would rotate the player to yaw 0.
            MoveData md = new MoveData
            {
                Yaw = _yaw,
                Pitch = _pitch
            };

            if (enabled)
            {
                md.Move = InputManager.MoveDir.normalized;
                md.Sprint = InputManager.IsSprinting;
                md.Jump = _jumpQueued;
            }

            _jumpQueued = false;
            return md;
        }

        #endregion

        #region Prediction

        [Replicate]
        private void Move(MoveData md, ReplicateState state = ReplicateState.Invalid, Channel channel = Channel.Unreliable)
        {
            float delta = (float)TimeManager.TickDelta;

            if (state.IsFuture())
            {
                //No input for this tick (late / lost packet): keep looking the same way and
                //keep moving for a short while, then stop. Jump is never repeated.
                md = _lastCreatedMove;
                md.Jump = false;
                _predictedTicks++;
                if (_predictedTicks > MAX_PREDICTED_TICKS)
                {
                    md.Move = Vector2.zero;
                    md.Sprint = false;
                }
            }
            else
            {
                _predictedTicks = 0;
                _lastCreatedMove = md;
            }

            //Never trust the client: sanitize everything that came from the network.
            float yaw = Sanitize(md.Yaw);
            float pitch = Mathf.Clamp(Sanitize(md.Pitch), -lookXLimit, lookXLimit);
            Vector2 input = Vector2.ClampMagnitude(md.Move, 1f);
            if (float.IsNaN(input.x) || float.IsNaN(input.y))
                input = Vector2.zero;

            transform.rotation = Quaternion.Euler(0f, yaw, 0f);
            if (cameraHolder != null)
                cameraHolder.localRotation = Quaternion.Euler(pitch, 0f, 0f);

            //Other players are moved by their NetworkTransform (or by their own Move on the server),
            //make sure their colliders are up to date before we collide with them.
            Physics.SyncTransforms();

            CheckIfGrounded();

            if (isGrounded && _verticalVelocity < 0f)
                _verticalVelocity = 0f;

            if (md.Jump && isGrounded)
                _verticalVelocity += Mathf.Sqrt(jumpHeight * -3.0f * -gravity);

            _verticalVelocity -= gravity * delta;

            Vector3 moveDir = new Vector3(input.x, 0f, input.y) * (md.Sprint ? runningSpeed : walkingSpeed);
            moveDir = transform.TransformDirection(moveDir);
            moveDir.y = _verticalVelocity;

            //CharacterController.Move is blocked by the other players' CharacterControllers,
            //this is what stops players from walking through each other.
            characterController.Move(moveDir * delta);
        }

        public override void CreateReconcile()
        {
            ReconcileData rd = new ReconcileData
            {
                Position = transform.position,
                Yaw = transform.eulerAngles.y,
                VerticalVelocity = _verticalVelocity
            };
            Reconciliation(rd);
        }

        [Reconcile]
        private void Reconciliation(ReconcileData rd, Channel channel = Channel.Unreliable)
        {
            transform.position = rd.Position;
            transform.rotation = Quaternion.Euler(0f, rd.Yaw, 0f);
            _verticalVelocity = rd.VerticalVelocity;

            //Without this the CharacterController keeps its old internal position.
            Physics.SyncTransforms();
        }

        #endregion

        #region Look

        private void LateUpdate()
        {
            if (!IsOwner)
                return;

            Vector2 look = InputManager.LookDir;
            _yaw = Mathf.Repeat(_yaw + look.x * lookSpeed, 360f);
            _pitch = Mathf.Clamp(_pitch - look.y * lookSpeed, -lookXLimit, lookXLimit);

            if (cameraHolder == null)
                return;

            //Position: interpolate between the last two ticks (0 = just ticked, 1 = next tick is due).
            float alpha = Mathf.Clamp01((float)TimeManager.GetPreciseTick(TickType.LocalTick).PercentAsDouble);
            Vector3 rootPosition = Vector3.Lerp(_prevTickPosition, _currTickPosition, alpha);

            //Rotation: follows the mouse every frame, not once per tick. The player root only gets
            //the yaw in Move(), so the camera is driven in world space (and overrides the smoother).
            Quaternion rotation = Quaternion.Euler(_pitch, _yaw, 0f);
            Vector3 offset = Quaternion.Euler(0f, _yaw, 0f) * _cameraLocalOffset;

            cameraHolder.SetPositionAndRotation(rootPosition + offset, rotation);
        }

        #endregion

        #region Teleport

        /// <summary>
        /// Moves the player and resets the prediction. Call it on the server AND on the owner
        /// (see MyClient.S_SetPosition / TRpc_SetPosition), otherwise old inputs would be replayed.
        /// </summary>
        public void Teleport(Vector3 position, Quaternion rotation)
        {
            CharacterController cc = characterController;
            bool wasEnabled = cc != null && cc.enabled;
            if (wasEnabled)
                cc.enabled = false;

            transform.SetPositionAndRotation(position, rotation);

            if (wasEnabled)
                cc.enabled = true;

            Physics.SyncTransforms();

            _yaw = rotation.eulerAngles.y;
            _pitch = 0f;
            _verticalVelocity = 0f;
            _jumpQueued = false;
            _lastCreatedMove = new MoveData { Yaw = _yaw };
            _predictedTicks = 0;
            _prevTickPosition = _currTickPosition = position;

            ClearReplicateCache();
        }

        #endregion

        public void CheckIfGrounded()
        {
            Vector3 origin = transform.TransformPoint(_groundedLocalOffset);
            isGrounded = Physics.Raycast(origin, Vector3.down, groundedDistance, groundMask);
        }

        private static float Sanitize(float value)
        {
            return float.IsNaN(value) || float.IsInfinity(value) ? 0f : value;
        }
    }
}