package rs.ui
{
   import fl.transitions.easing.*;
   import flash.display.MovieClip;
   import flash.events.Event;
   import flash.events.KeyboardEvent;
   import flash.external.ExternalInterface;
   import flash.utils.getDefinitionByName;
   import rs.document.GFxDocument;
   import rs.events.VoiceRecEvent;
   import rs.misc.CI_Codes;
   import rs.misc.Keymap;
   import rs.misc.Utils;
   import scaleform.gfx.KeyboardEventEx;
   
   [Embed(source="/_assets/assets.swf", symbol="symbol86")]
   public class Menu extends ScreenItem
   {
      
      private static var TWEEN_RATE:* = 0.3;
      
      private static var TWEEN_MOVE:* = Regular.easeOut;
      
      private static var TWEEN_FADE:* = Regular.easeInOut;
      
      internal var MASK_LB:int = 1;
      
      internal var MASK_RB:int = 2;
      
      internal var _bLocked:Boolean = false;
      
      internal var _bWrap:Boolean = true;
      
      internal var _bGrowUp:Boolean = false;
      
      internal var _MenuItems:Array;
      
      internal var _AllMenuItems:Array;
      
      internal var _ItemY:int;
      
      internal var _ItemTweeningCount:int;
      
      internal var _PrevFocusIndex:int = -1;
      
      internal var _FocusIndex:int;
      
      internal var _LastFocusUID:int;
      
      internal var _bDefaults:Boolean = true;
      
      internal var _bHasOptions:Boolean = false;
      
      internal var _bEchoKeysToUC:Boolean = false;
      
      internal var _bDebugMenuLast:Boolean = false;
      
      internal var _bDebugFrontendAvailable:Boolean = false;
      
      internal var _KeyMask:uint;
      
      internal var _Indent:uint;
      
      internal var _Offset:uint = 10;
      
      internal var _LastPerspState:int = -1;
      
      public var _bDisableNavigation:Boolean = false;
      
      public function Menu()
      {
         super();
         trace(this,"::Menu() in",this.parent,this.parent.name,(parent as MovieClip).currentFrame);
         if((parent as MovieClip).currentFrame > 1)
         {
            this.Init();
         }
         else
         {
            loaderInfo.addEventListener(Event.INIT,this.OnInit);
         }
      }
      
      public function OnInit(param1:Event) : *
      {
         loaderInfo.removeEventListener(Event.INIT,this.OnInit);
         this.Init();
      }
      
      public function Init() : void
      {
         var _loc1_:int = 0;
         trace(this,"::Init()",Utils.GetFullPath(this),currentFrame,"_bGrowUp",this._bGrowUp,"_bWrap",this._bWrap);
         this._MenuItems = [];
         this._AllMenuItems = [];
         this._ItemY = 0;
         stage.addEventListener(KeyboardEvent.KEY_DOWN,this.OnKeyDownEvent,false,0,true);
         stage.addEventListener(KeyboardEvent.KEY_UP,this.OnKeyUpEvent,false,0,true);
         addEventListener(Event.ENTER_FRAME,this.OnEnterFrame,false,0,true);
         stage.addEventListener("OnPromptClickedRedirect",this.OnPromptClickedRedirectEvent,false,0,true);
         stage.addEventListener("OnVoiceCommandRedirect",this.OnVoiceCommandRedirectEvent,false,0,true);
      }
      
      public function Destroy() : void
      {
         trace(this,"Destroy()");
         var _loc1_:int = 0;
         while(_loc1_ < this._AllMenuItems.length)
         {
            removeChild(this._AllMenuItems[_loc1_]);
            _loc1_++;
         }
         stage.removeEventListener(KeyboardEvent.KEY_DOWN,this.OnKeyDownEvent);
         stage.removeEventListener(KeyboardEvent.KEY_UP,this.OnKeyUpEvent);
         removeEventListener(Event.ENTER_FRAME,this.OnEnterFrame);
         stage.removeEventListener("OnPromptClickedRedirect",this.OnPromptClickedRedirectEvent);
         stage.removeEventListener("OnVoiceCommandRedirect",this.OnVoiceCommandRedirectEvent);
      }
      
      internal function AddTestData() : *
      {
         trace("Using class testdata");
         var _loc1_:Boolean = false;
         if(!_loc1_)
         {
            this.AddButton(100,"NEW",true,true,false,"$Menu.");
            this.AddButton(110,"LOAD",true,false,true,"$Menu.");
            this.AddButton(120,"SAVE",true,false,false,"$Menu.");
            this.AddIndent(40);
            this.AddButton(150,"QUIT",true,false,false,"$Menu.");
            this.AddSlider(200,"GAMMA",10,false,false,"$Menu.");
            this.AddListItem(210,"DIFFICULTY","EASY,NORMAL,HARD",false,"$Menu.");
            this._LastFocusUID = 120;
         }
      }
      
      public function TestMenu() : *
      {
         var _loc1_:Boolean = false;
         var _loc2_:Function = null;
         trace(this,"::TestMenu()");
         try
         {
            _loc2_ = root["TestMenu"];
            if(_loc2_ != null)
            {
               trace("Calling root\'s TestMenu() function");
               _loc1_ = true;
               _loc2_(this);
            }
         }
         catch(e:ReferenceError)
         {
         }
         if(!_loc1_)
         {
            this.AddTestData();
         }
      }
      
      public function SetLocked(param1:Boolean) : *
      {
         this._bLocked = param1;
         trace(this,"::SetLocked()",this._bLocked);
      }
      
      public function SetKeyEcho(param1:Boolean) : *
      {
         this._bEchoKeysToUC = param1;
         trace(this,"::SetKeyEcho()",this._bEchoKeysToUC);
      }
      
      internal function SetupIntro() : void
      {
         var _loc4_:int = 0;
         var _loc1_:int = 0;
         var _loc2_:int = int(this._AllMenuItems.length);
         while(_loc2_ > 0)
         {
            _loc1_++;
            _loc2_ -= 5;
         }
         var _loc3_:int = 0;
         while(_loc3_ < this._AllMenuItems.length)
         {
            _loc4_ = 10 - int(_loc3_ / _loc1_);
            if(_loc4_ < 1)
            {
               _loc4_ = 1;
            }
            this._AllMenuItems[_loc3_].gotoAndPlay(_loc4_);
            _loc3_++;
         }
      }
      
      public function Outro() : void
      {
         var _loc2_:int = 0;
         var _loc1_:int = 0;
         while(_loc1_ < this._AllMenuItems.length)
         {
            _loc2_ = 30 - int(_loc1_);
            if(_loc2_ < 20)
            {
               _loc2_ = 30;
            }
            this._AllMenuItems[_loc1_].gotoAndPlay(_loc2_);
            _loc1_++;
         }
      }
      
      internal function AddItemToMenu(param1:MovieClip, param2:Boolean) : *
      {
         if(param2)
         {
            param1.alpha = 0.5;
            param1.Disabled = true;
         }
         else
         {
            this._MenuItems.push(param1);
         }
         addChild(param1);
         param1.x = this._Indent;
         param1.y = this._ItemY;
         this._ItemY += param1.height + param1.HeightAdjust() + this._Offset;
         this._AllMenuItems.push(param1);
      }
      
      public function SetOffset(param1:int) : *
      {
         this._Offset = param1;
      }
      
      public function AddIndent(param1:int) : *
      {
         this._Indent = param1;
      }
      
      public function AddButton(param1:int, param2:String, param3:Boolean, param4:Boolean, param5:Boolean, param6:String) : void
      {
         trace(this,"::AddButton()",param1,param2,param3,param4,param6);
         var _loc7_:Button = new Button();
         _loc7_.Init(this,param1,param2,param3,param4,param6);
         this.AddItemToMenu(_loc7_,param5);
         _loc7_.PostInit();
      }
      
      public function AddButtonCentered(param1:int, param2:String, param3:Boolean, param4:Boolean, param5:Boolean, param6:String) : void
      {
         var NewButton:Button;
         var IconClass:Class = null;
         var UID:int = param1;
         var ItemName:String = param2;
         var bAllowRollOver:Boolean = param3;
         var bShowNew:Boolean = param4;
         var bDisabled:Boolean = param5;
         var LocBase:String = param6;
         trace(this,"::AddButtonCentered()",UID,ItemName,bAllowRollOver,bShowNew,LocBase);
         try
         {
            IconClass = getDefinitionByName("Button_Centered") as Class;
         }
         catch(e:ReferenceError)
         {
            return;
         }
         NewButton = new IconClass();
         trace("NewButton",NewButton);
         NewButton.Init(this,UID,ItemName,bAllowRollOver,bShowNew,LocBase);
         this.AddItemToMenu(NewButton,bDisabled);
         NewButton.PostInit();
      }
      
      public function AddButtonSaveGame(param1:int, param2:String, param3:Boolean, param4:Boolean, param5:String) : void
      {
         trace(this,"::AddButtonSaveGame()",param1,param2,param3,param5);
         var _loc6_:ButtonSaveGame = new ButtonSaveGame();
         _loc6_.Init(this,param1,param2,param3,param5);
         this.AddItemToMenu(_loc6_,param4);
         _loc6_.PostInit();
         this._bHasOptions = true;
      }
      
      public function AddLogo(param1:int, param2:String, param3:String, param4:Boolean, param5:String) : void
      {
         trace(this,"::AddLogo()",param1,param2,param3,param5);
         var _loc6_:Logo = new Logo();
         _loc6_.Init(this,param1,param2,param3,param5);
         this.AddItemToMenu(_loc6_,param4);
         _loc6_.PostInit();
         this._bHasOptions = true;
      }
      
      public function AddSlider(param1:int, param2:String, param3:Number, param4:Boolean, param5:Boolean, param6:String) : *
      {
         trace(this,"::AddSlider()",param1,param2,param3,param4,param6);
         var _loc7_:Slider = new Slider();
         _loc7_.Init(this,param1,param2,param3,param4,param6);
         this.AddItemToMenu(_loc7_,param5);
         _loc7_.PostInit();
         this._bHasOptions = true;
      }
      
      public function AddListItem(param1:int, param2:String, param3:String, param4:Boolean, param5:String) : *
      {
         trace(this,"::AddListItem()",param1,param2,param3,param5);
         var _loc6_:ListItem = new ListItem();
         _loc6_.Init(this,param1,param2,param3,param5);
         this.AddItemToMenu(_loc6_,param4);
         _loc6_.PostInit();
         this._bHasOptions = true;
      }
      
      public function SetButtonExponent(param1:String, param2:String, param3:String) : *
      {
         var _loc4_:MenuItem = getChildByName(param1.toUpperCase()) as MenuItem;
         if(_loc4_ == null)
         {
            trace(this,"::SetButtonExponent() -- Button not found:",param1);
            return;
         }
         _loc4_.SetExponent(param2,param3);
      }
      
      public function SetLastUID(param1:int) : *
      {
         trace(this,"::SetLastUID()",param1);
         this._LastFocusUID = param1;
      }
      
      public function SetDebugMenuAvailable(param1:Boolean) : void
      {
         this._bDebugFrontendAvailable = param1;
         trace(this,"::SetDebugMenuAvailable()",this._bDebugFrontendAvailable);
      }
      
      internal function SetInitialFocus() : *
      {
         if(this._LastFocusUID == 0)
         {
            this._LastFocusUID = this._MenuItems[0].GetUID();
         }
         var _loc1_:int = 0;
         while(_loc1_ < this._MenuItems.length)
         {
            if(this._MenuItems[_loc1_].GetUID() == this._LastFocusUID)
            {
               break;
            }
            _loc1_++;
         }
         if(_loc1_ >= this._MenuItems.length)
         {
            _loc1_ = 0;
         }
         this._FocusIndex = _loc1_;
         this._LastFocusUID = this._MenuItems[this._FocusIndex].GetUID();
         this._MenuItems[this._FocusIndex].SetFocus();
      }
      
      public function GetFocusIndex() : int
      {
         return this._FocusIndex;
      }
      
      public function HasFocus(param1:MovieClip) : Boolean
      {
         var _loc2_:int = 0;
         _loc2_ = 0;
         while(_loc2_ < this._MenuItems.length)
         {
            if(this._MenuItems[_loc2_] == param1)
            {
               break;
            }
            _loc2_++;
         }
         return this._FocusIndex == _loc2_;
      }
      
      public function WhoHasFocus() : MovieClip
      {
         return this._MenuItems[this._FocusIndex];
      }
      
      public function DoSetFocus(param1:MovieClip) : void
      {
         var _loc2_:GFxDocument = GFxDocument.GetInstance();
         if(this._bLocked || Boolean(_loc2_) && Boolean(_loc2_.bInputBlocked))
         {
            return;
         }
         var _loc3_:int = 0;
         while(_loc3_ < this._MenuItems.length)
         {
            if(this._MenuItems[_loc3_] == param1)
            {
               this._FocusIndex = _loc3_;
               this._LastFocusUID = this._MenuItems[this._FocusIndex].GetUID();
               this._MenuItems[_loc3_].SetFocus();
               return;
            }
            _loc3_++;
         }
      }
      
      public function RefreshFocus() : void
      {
         this._MenuItems[this._FocusIndex].Contents.gotoAndStop("over");
         this._MenuItems[this._FocusIndex].SetFocus();
      }
      
      public function DoPress(param1:MovieClip, param2:Boolean) : void
      {
         var _loc5_:Boolean = false;
         var _loc3_:GFxDocument = GFxDocument.GetInstance();
         if(this._bLocked || Boolean(_loc3_) && Boolean(_loc3_.bInputBlocked))
         {
            return;
         }
         var _loc4_:int = 0;
         while(_loc4_ < this._MenuItems.length)
         {
            if(this._MenuItems[_loc4_] == param1)
            {
               this._FocusIndex = _loc4_;
               break;
            }
            _loc4_++;
         }
         if(this._PrevFocusIndex != this._FocusIndex && this._PrevFocusIndex >= 0)
         {
            this._MenuItems[this._PrevFocusIndex].Contents.gotoAndStop("up");
            ExternalInterface.call("XI_OnLostFocus",16);
            this._MenuItems[this._PrevFocusIndex].Update(false);
            this._PrevFocusIndex = this._FocusIndex;
            _loc5_ = true;
         }
         this._MenuItems[this._FocusIndex].Contents.gotoAndStop("down");
         if(_loc5_)
         {
            ExternalInterface.call("XI_OnFocus",16);
            this._MenuItems[this._FocusIndex].Update(true);
         }
         this._MenuItems[this._FocusIndex].RunAction(param2);
      }
      
      internal function OnPressA() : *
      {
         this.DoPress(this._MenuItems[this._FocusIndex],false);
      }
      
      internal function OnPressB() : *
      {
         if(Utils.IsInGame())
         {
            ExternalInterface.call("XI_OnBack");
         }
         else
         {
            (parent as MovieClip).gotoAndPlay("Outro");
         }
      }
      
      internal function OnPressY() : *
      {
         if(this._bHasOptions)
         {
            if(!this._bDefaults)
            {
               this.SetDefaults();
            }
            else
            {
               this._MenuItems[this._FocusIndex].OnPressY();
            }
         }
         else
         {
            ExternalInterface.call("XI_OnY");
         }
      }
      
      internal function OnPressX() : *
      {
         trace("XI_OnX()");
         ExternalInterface.call("XI_OnX");
      }
      
      internal function OnPressStart() : *
      {
         trace("XI_OnStart()");
         ExternalInterface.call("XI_OnStart");
      }
      
      internal function MoveUPDown(param1:int) : void
      {
         var _loc2_:int = this._FocusIndex + param1;
         if(this._bWrap)
         {
            if(_loc2_ > this._MenuItems.length - 1)
            {
               _loc2_ = 0;
            }
            else if(_loc2_ < 0)
            {
               _loc2_ = this._MenuItems.length - 1;
            }
         }
         else if(_loc2_ > this._MenuItems.length - 1)
         {
            _loc2_ = this._MenuItems.length - 1;
         }
         else if(_loc2_ < 0)
         {
            _loc2_ = 0;
         }
         this.DoSetFocus(this._MenuItems[_loc2_]);
      }
      
      internal function MoveLeft() : *
      {
         this._MenuItems[this._FocusIndex].Decrement();
      }
      
      internal function MoveRight() : *
      {
         this._MenuItems[this._FocusIndex].Increment();
      }
      
      internal function MoveMin() : *
      {
         if(this._bHasOptions)
         {
            this._MenuItems[this._FocusIndex].MoveMin();
         }
      }
      
      internal function MoveMax() : *
      {
         if(this._bHasOptions)
         {
            this._MenuItems[this._FocusIndex].MoveMax();
         }
      }
      
      internal function OnKeyDownEvent(param1:KeyboardEvent) : *
      {
         if(!this._MenuItems.length)
         {
            if(param1.keyCode == Keymap.KEY_B)
            {
               this.OnPressB();
            }
            return;
         }
         var _loc6_:KeyboardEventEx = null;
         var _loc2_:GFxDocument = GFxDocument.GetInstance();
         if(this._bLocked || Boolean(_loc2_) && Boolean(_loc2_.bInputBlocked))
         {
            return;
         }
         var _loc3_:uint = 0;
         if(param1 is KeyboardEventEx)
         {
            _loc6_ = param1 as KeyboardEventEx;
            _loc3_ = _loc6_.controllerIdx;
         }
         var _loc4_:Boolean = Utils.IsKeyRepeat();
         var _loc5_:int = param1.keyCode as int;
         if(this._bEchoKeysToUC)
         {
            ExternalInterface.call("XI_OnKey",_loc5_,true);
         }
         switch(_loc5_)
         {
            case Keymap.KEY_A:
               if(!_loc4_ && !this._bDisableNavigation)
               {
                  this.OnPressA();
               }
               break;
            case Keymap.KEY_B:
               if(!_loc4_)
               {
                  this.OnPressB();
               }
               break;
            case Keymap.KEY_X:
               if(!_loc4_)
               {
                  this.OnPressX();
               }
               break;
            case Keymap.KEY_Y:
               if(!_loc4_)
               {
                  this.OnPressY();
               }
               break;
            case Keymap.KEY_L_UP:
            case Keymap.KEY_UP:
               if(!this._bDisableNavigation)
               {
                  this.MoveUPDown(-1);
               }
               break;
            case Keymap.KEY_L_DOWN:
            case Keymap.KEY_DOWN:
               if(!this._bDisableNavigation)
               {
                  this.MoveUPDown(1);
               }
               break;
            case Keymap.KEY_L_LEFT:
            case Keymap.KEY_LEFT:
               this.MoveLeft();
               break;
            case Keymap.KEY_L_RIGHT:
            case Keymap.KEY_RIGHT:
               this.MoveRight();
               break;
            case Keymap.KEY_START:
               if(_loc2_.bUsingDPad)
               {
                  if(!_loc4_)
                  {
                     this.OnPressStart();
                  }
               }
               break;
            case Keymap.KEY_LB:
               if(!_loc4_)
               {
                  this.MoveMin();
               }
               this._KeyMask |= this.MASK_LB;
               this.CheckDebugLevelSelect();
               break;
            case Keymap.KEY_RB:
               if(!_loc4_)
               {
                  this.MoveMax();
               }
               this._KeyMask |= this.MASK_RB;
               this.CheckDebugLevelSelect();
               break;
            case Keymap.KEY_LT:
            case Keymap.KEY_RT:
            case Keymap.KEY_LEFT_HAT:
               ExternalInterface.call("XI_DetectNetworkDebugCheat",_loc5_,_loc4_);
         }
      }
      
      internal function OnKeyUpEvent(param1:KeyboardEvent) : *
      {
         var _loc4_:KeyboardEventEx = null;
         var _loc2_:uint = 0;
         if(param1 is KeyboardEventEx)
         {
            _loc4_ = param1 as KeyboardEventEx;
            _loc2_ = _loc4_.controllerIdx;
         }
         var _loc3_:int = param1.keyCode as int;
         if(this._bEchoKeysToUC)
         {
            ExternalInterface.call("XI_OnKey",_loc3_,false);
         }
         switch(_loc3_)
         {
            case Keymap.KEY_LB:
               this._KeyMask &= ~this.MASK_LB;
               break;
            case Keymap.KEY_RB:
               this._KeyMask &= ~this.MASK_RB;
               break;
            case Keymap.KEY_LEFT_HAT:
               ExternalInterface.call("XI_PurgeNetworkDebugCheat");
         }
      }
      
      internal function CheckDebugLevelSelect() : *
      {
         if(this._bDebugFrontendAvailable)
         {
            if((this._KeyMask & (this.MASK_LB | this.MASK_RB)) == (this.MASK_LB | this.MASK_RB))
            {
               if(!this._bDebugMenuLast)
               {
                  this._bDebugMenuLast = true;
                  ExternalInterface.call("XI_OpenDebugLevelSelect");
               }
            }
            else
            {
               this._bDebugMenuLast = false;
            }
         }
         if(!Utils.IsInGame())
         {
            this.OnVoiceCommandRedirectEvent(new VoiceRecEvent("OnVoiceCommandRedirect","UI_NORMAL"));
         }
      }
      
      internal function SyncTeamTakedownRow() : void
      {
         var _loc1_:ListItem = getChildByName("PERSPECTIVE") as ListItem;
         var _loc2_:ListItem = getChildByName("TEAM TAKEDOWN CAMERA") as ListItem;
         if(_loc1_ == null || _loc2_ == null)
         {
            return;
         }
         if(_loc1_._State == this._LastPerspState)
         {
            return;
         }
         this._LastPerspState = _loc1_._State;
         var _loc3_:Boolean = _loc1_._State == 1;
         var _loc4_:MovieClip = this._FocusIndex >= 0 && this._FocusIndex < this._MenuItems.length ? this._MenuItems[this._FocusIndex] : null;
         var _loc5_:MovieClip = this._PrevFocusIndex >= 0 && this._PrevFocusIndex < this._MenuItems.length ? this._MenuItems[this._PrevFocusIndex] : null;
         var _loc6_:int = this._MenuItems.indexOf(_loc2_);
         if(_loc3_)
         {
            _loc2_.alpha = 1;
            _loc2_.Disabled = false;
            _loc2_._ItemText.text = _loc2_._Names[_loc2_._State];
            _loc2_._LeftClicker.visible = _loc2_._State > 0;
            _loc2_._RightClicker.visible = _loc2_._State < _loc2_._Names.length - 1;
            if(_loc6_ < 0)
            {
               var _loc7_:int = this._MenuItems.indexOf(_loc1_);
               if(_loc7_ >= 0)
               {
                  this._MenuItems.splice(_loc7_ + 1,0,_loc2_);
               }
               else
               {
                  this._MenuItems.push(_loc2_);
               }
            }
         }
         else
         {
            if(_loc4_ == _loc2_)
            {
               _loc2_.Contents.gotoAndStop("up");
               _loc2_.Update(false);
               _loc4_ = _loc1_;
            }
            if(_loc5_ == _loc2_)
            {
               _loc5_ = _loc1_;
            }
            _loc2_.alpha = 0.5;
            _loc2_.Disabled = true;
            _loc2_._ItemText.text = "3rd Person";
            _loc2_._LeftClicker.visible = false;
            _loc2_._RightClicker.visible = false;
            if(_loc6_ >= 0)
            {
               this._MenuItems.splice(_loc6_,1);
            }
         }
         if(_loc4_ != null)
         {
            var _loc8_:int = this._MenuItems.indexOf(_loc4_);
            if(_loc8_ >= 0)
            {
               this._FocusIndex = _loc8_;
               this._LastFocusUID = _loc4_.GetUID();
            }
         }
         if(_loc5_ != null)
         {
            var _loc9_:int = this._MenuItems.indexOf(_loc5_);
            if(_loc9_ >= 0)
            {
               this._PrevFocusIndex = _loc9_;
            }
         }
      }
      
      public function OnEnterFrame(param1:Event) : *
      {
         if(!this._AllMenuItems.length)
         {
            if(ExternalInterface.call("XI_Get",32000,"AKVR") != 1)
            {
               return;
            }
            this.AddListItem(32001,"RENDERING",">Native<,>AFW (Experimental)<,>Mono<,>Fast (RECON)<",false,"");
            this.AddSlider(32002,"WORLD SCALE",1,true,false,"");
            this.AddSlider(32003,"PICTURE PER EYE (RESTART)",1,true,false,"");
            this.AddSlider(32004,"FOV SCALE",1,true,false,"");
            this.AddButton(32005,"CURRENT RESOLUTION",false,false,true,"");
            this.SetButtonExponent("CURRENT RESOLUTION",String(ExternalInterface.call("XI_Get",32005,"AKVR")) + " x " + String(ExternalInterface.call("XI_Get",32006,"AKVR")),"");
            this.AddListItem(32007,"DLSS (RESTART)",">Off<,>DLAA<,>Ultra Quality<,>Quality<,>Balanced<,>Performance<",false,"");
            this.AddListItem(32008,"DLSS MODEL (LIVE)",">Default (K)<,>K<,>J<,>M<,>L<",false,"");
            this.AddListItem(32012,"PICTURE SHARPENING (LIVE)",">Off<,>10%<,>20%<,>30%<,>40%<,>50%<,>60%<,>70%<,>80%<,>90%<,>100%<",false,"");
            this.AddListItem(32009,"TEXTURE SHARPNESS (LIVE)",">Off<,>Full<,>Mild<",false,"");
            this.AddListItem(32010,"PERSPECTIVE",">3rd Person<,>1st Person<",false,"");
            this.AddListItem(32014,"TEAM TAKEDOWN CAMERA",">1st Person<,>3rd Person<",false,"");
            this.AddListItem(32015,"SHOW BLUE TAKEDOWN HIGHLIGHT",">Off<,>On<",false,"");
            this.AddSlider(32013,"HAND SMOOTHING",1,true,false,"");
            this.AddListItem(32011,"CPU PHYSX (RESTART)",">Off<,>On<",false,"");
            this.AddButton(32018,"MOVEMENT VIGNETTE",false,false,true,"");
            this.SetButtonExponent("MOVEMENT VIGNETTE","Coming Later","");
            this.AddButton(32019,"SNAP TURN",false,false,true,"");
            this.SetButtonExponent("SNAP TURN","Coming Later","");
            this._LastPerspState = -1;
            this.SyncTeamTakedownRow();
            this.SetupIntro();
            this.SetInitialFocus();
            ExternalInterface.call("XI_Set",32000,"AKVR",1);
         }
         this.SyncTeamTakedownRow();
         if(this._PrevFocusIndex != this._FocusIndex)
         {
            if(this._PrevFocusIndex >= 0)
            {
               this._MenuItems[this._PrevFocusIndex].Contents.gotoAndStop("up");
               ExternalInterface.call("XI_OnLostFocus",16);
               this._MenuItems[this._PrevFocusIndex].Update(false);
            }
            this._PrevFocusIndex = this._FocusIndex;
            this._MenuItems[this._FocusIndex].Contents.gotoAndStop("over");
            ExternalInterface.call("XI_OnFocus",16);
            this._MenuItems[this._FocusIndex].Update(true);
         }
         var _loc2_:* = this.AllOnDefaults();
         if(_loc2_ != this._bDefaults)
         {
            this._bDefaults = _loc2_;
            ExternalInterface.call("XI_SetIsUsingDefaults",this._bDefaults);
         }
      }
      
      public function SetDefaults() : void
      {
         trace("SetDefaults");
         ExternalInterface.call("XI_OnOptionsToDefault");
         var _loc1_:int = 0;
         while(_loc1_ < this._MenuItems.length)
         {
            this._MenuItems[_loc1_].SetDefault();
            _loc1_++;
         }
      }
      
      public function AllOnDefaults() : Boolean
      {
         var _loc1_:int = 0;
         while(_loc1_ < this._MenuItems.length)
         {
            if(this._MenuItems[_loc1_].IsDefault() == false)
            {
               return false;
            }
            _loc1_++;
         }
         return true;
      }
      
      public function HaveOptionsChanged() : Boolean
      {
         var _loc1_:int = 0;
         while(_loc1_ < this._MenuItems.length)
         {
            if(this._MenuItems[_loc1_].HasChanged() == true)
            {
               return true;
            }
            _loc1_++;
         }
         return false;
      }
      
      public function RestoreInitialValues() : void
      {
         var _loc1_:int = 0;
         while(_loc1_ < this._MenuItems.length)
         {
            this._MenuItems[_loc1_].RestoreInitialValue();
            _loc1_++;
         }
      }
      
      public function UpdateInitialValues() : void
      {
         var _loc1_:int = 0;
         while(_loc1_ < this._MenuItems.length)
         {
            this._MenuItems[_loc1_].UpdateInitialValue();
            _loc1_++;
         }
      }
      
      public function get bWrap() : Boolean
      {
         return this._bWrap;
      }
      
      public function set bWrap(param1:Boolean) : void
      {
         this._bWrap = param1;
      }
      
      public function get bGrowUp() : Boolean
      {
         return this._bGrowUp;
      }
      
      public function set bGrowUp(param1:Boolean) : void
      {
         this._bGrowUp = param1;
      }
      
      internal function OnPromptClickedRedirectEvent(param1:KeyboardEvent) : *
      {
         if(!this._MenuItems.length)
         {
            if(param1.keyCode == CI_Codes.CI_UI_B)
            {
               this.OnPressB();
            }
            return;
         }
         var _loc2_:GFxDocument = GFxDocument.GetInstance();
         if(this._bLocked || Boolean(_loc2_) && Boolean(_loc2_.bInputBlocked))
         {
            return;
         }
         switch(param1.keyCode)
         {
            case CI_Codes.CI_UI_A:
               this.OnPressA();
               break;
            case CI_Codes.CI_UI_B:
               this.OnPressB();
               break;
            case CI_Codes.CI_UI_Y:
               this.OnPressY();
               break;
            case CI_Codes.CI_UI_X:
               this.OnPressX();
         }
      }
      
      internal function OnVoiceCommandRedirectEvent(param1:VoiceRecEvent) : *
      {
         var _loc2_:GFxDocument = GFxDocument.GetInstance();
         if(this._bLocked || Boolean(_loc2_) && Boolean(_loc2_.bInputBlocked))
         {
            return;
         }
         trace(this,"::OnVoiceCommandRedirectEvent()",param1.command);
         var _loc3_:int = 0;
         while(_loc3_ < this._MenuItems.length)
         {
            if(this._MenuItems[_loc3_].OnVoiceCommand(param1.command))
            {
               return;
            }
            _loc3_++;
         }
      }
      
      public function RemoveItemFromMenuItems(param1:int) : *
      {
         var _loc2_:ListItem = this._MenuItems[param1];
         _loc2_.Disabled = true;
         var _loc3_:Array = this._MenuItems.splice(param1,1);
         var _loc4_:ListItem = _loc3_[0];
      }
      
      public function InsertItemFromAllMenuItemsIntoMenuItems(param1:int, param2:int) : *
      {
         var _loc3_:ListItem = this._AllMenuItems[param1];
         _loc3_.Disabled = false;
         this._MenuItems.splice(param2,0,_loc3_);
      }
      
      public function SetAlphaOfMenuItem(param1:int, param2:Number) : *
      {
         var _loc3_:MovieClip = this._AllMenuItems[param1];
         _loc3_.alpha = param2;
      }
   }
}

